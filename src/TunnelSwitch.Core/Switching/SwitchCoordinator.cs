using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.Core.Switching;

public enum SwitchOrigin
{
    User,
    Startup,
    Repair,
    Pipe,
    Console,
}

public enum SwitchOutcome
{
    Succeeded,
    Busy,
    Rejected,
    NeedsExitNode,
    Failed,
    ReturnedToPrevious,
    Cancelled,
}

public sealed record SwitchResult(
    SwitchOutcome Outcome,
    VpnMode Target,
    VpnMode? Final,
    bool Verified,
    string? Reason = null,
    string? FailedStage = null)
{
    public bool Succeeded => Outcome == SwitchOutcome.Succeeded;
    public string FinalName => Final is { } mode ? ModeText.Name(mode) : "Unknown";
}

/// <summary>
/// Runs one plan at a time. Recovery uses the prior connection, while the result describes
/// the observed final connection (null if it cannot be confirmed).
/// </summary>
public sealed class SwitchCoordinator : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly PlanBuilder _plans;
    private readonly SwitchPorts _ports;
    private readonly StateStore _store;
    private readonly ISettingsStore _settings;
    private readonly IStateFile _stateFile;
    private readonly IPowerEvents? _power;
    private readonly PublicIpCache _publicIp;
    private readonly ISystemProbe _probe;
    private readonly TimeProvider _time;
    private readonly SwitchTimings _timings;
    private readonly ILogger _logger;
    private sealed record ActiveSwitch(Guid Id, CancellationTokenSource Cancellation);
    private volatile ActiveSwitch? _active;
    private volatile bool _cancelToDirect;
    private volatile Deadline? _currentDeadline;

    public SwitchCoordinator(
        PlanBuilder plans,
        SwitchPorts ports,
        StateStore store,
        ISettingsStore settings,
        IStateFile stateFile,
        PublicIpCache publicIp,
        TimeProvider time,
        SwitchTimings timings,
        IPowerEvents? power = null,
        ILogger<SwitchCoordinator>? logger = null,
        ISystemProbe? probe = null)
    {
        _plans = plans;
        _ports = ports;
        _store = store;
        _settings = settings;
        _stateFile = stateFile;
        _publicIp = publicIp;
        _probe = probe ?? new SystemProbe(ports, publicIp, time);
        _time = time;
        _timings = timings;
        _power = power;
        _logger = (ILogger?)logger ?? NullLogger.Instance;

        if (_power is not null)
        {
            _power.Suspending += OnSuspending;
            _power.Resumed += OnResumed;
        }
    }

    public event EventHandler<SwitchResult>? Completed;

    public bool IsBusy => _gate.CurrentCount == 0;

    // Setup and sign-in changes touch the same resources as a switch.
    public IDisposable? TryBeginMaintenance()
    {
        if (!_gate.Wait(0)) return null;
        if (!_shutdown.IsCancellationRequested) return new Lease(_gate);
        _gate.Release();
        return null;
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _held = gate;
        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Release();
    }

    public async Task<SwitchResult> SwitchAsync(VpnMode target, SwitchOrigin origin = SwitchOrigin.User, CancellationToken ct = default)
    {
        var started = _time.GetTimestamp();
        var id = Guid.NewGuid();
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["SwitchId"] = id, ["Target"] = target, ["Origin"] = origin,
        });
        _logger.LogInformation("{Event} {Target} via {Origin}, previous preference={Desired}",
            TraceKind.SwitchRequested, target, origin, _store.Current.Desired);
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogWarning("{Event} rejected {Target} in {ElapsedMs:0.0} ms. Active switch={ActiveSwitchId}",
                TraceKind.SwitchBusy, target, Elapsed(started), _active?.Id);
            return new SwitchResult(SwitchOutcome.Busy, target, null, false, "Another switch is in progress.");
        }

        // Keep the lease through completion notifications so Quit cannot dispose their dependencies.
        using var lease = new Lease(_gate);
        if (_shutdown.IsCancellationRequested)
        {
            return new SwitchResult(SwitchOutcome.Rejected, target, null, false, "Tunnel Switch is shutting down.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        _cancelToDirect = false;
        _active = new ActiveSwitch(id, cts);
        SwitchResult result;
        try
        {
            result = await RunAsync(target, origin, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            var observed = await ObserveAsync().ConfigureAwait(false);
            result = new SwitchResult(SwitchOutcome.Cancelled, target, ModeClassifier.ConfirmedMode(observed), false, "Switch cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Event} switch to {Target} could not finish", TraceKind.UnhandledError, target);
            var observed = await ObserveAsync().ConfigureAwait(false);
            _store.SetState(new FailedState(target, "Switch", ex.Message, null, false));
            result = new SwitchResult(SwitchOutcome.Failed, target, ModeClassifier.ConfirmedMode(observed), false, ex.Message);
        }
        finally
        {
            _active = null;
        }

        _logger.Log(result.Outcome is SwitchOutcome.Succeeded or SwitchOutcome.Cancelled ? LogLevel.Information : LogLevel.Warning,
            "{Event} {Target} via {Origin} in {ElapsedMs:0.0} ms. Outcome={Outcome}, final={Final}, " +
            "verified={Verified}, failed stage={FailedStage}, reason={Reason}",
            TraceKind.SwitchFinished, target, origin, Elapsed(started), result.Outcome,
            result.Final is { } final ? ModeText.ToEffective(final) : EffectiveMode.Unknown, result.Verified,
            result.FailedStage, result.Reason);
        Completed?.Invoke(this, result);
        return result;
    }

    /// <summary>Stops the running switch after its current atomic step and returns to the previous mode.</summary>
    public void Cancel(bool toDirect = false)
    {
        var active = _active;
        if (active == null) return;
        _cancelToDirect = toDirect;
        _logger.LogInformation("{Event} for {SwitchId}, return to Direct={ToDirect}", TraceKind.CancelRequested, active.Id, toDirect);
        try
        {
            active.Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task ShutdownAsync(TimeSpan wait)
    {
        _logger.LogInformation("{Event} waiting up to {TimeoutMs} ms for switch {SwitchId}", TraceKind.Shutdown, wait.TotalMilliseconds, _active?.Id);
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (await _gate.WaitAsync(wait).ConfigureAwait(false))
        {
            _gate.Release();
        }
        else
        {
            _logger.LogWarning("Shutdown wait expired while switch {SwitchId} was still active", _active?.Id);
        }
    }

    public void Dispose()
    {
        if (_power is not null)
        {
            _power.Suspending -= OnSuspending;
            _power.Resumed -= OnResumed;
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    private async Task<SwitchResult> RunAsync(VpnMode target, SwitchOrigin origin, CancellationToken ct)
    {
        var settings = _settings.Current;
        var previous = _store.Current.Desired;

        var started = _time.GetTimestamp();
        var rejection = await CheckPreconditionsAsync(target, settings, ct).ConfigureAwait(false);
        _logger.LogDebug("{Event} in {ElapsedMs:0.0} ms. Accepted={Accepted}, failure policy={FailurePolicy}, " +
            "IP checks={VerifyPublicIp}, adapter fixup={AdapterFixup}, close Astrill={CloseAstrill}, " +
            "exit configured={ExitConfigured}, allow LAN={AllowLan}, manage tray={ManageTray}, poll={PollMs} ms",
            TraceKind.Preflight, Elapsed(started), rejection == null, settings.Switching.OnFailure,
            settings.Switching.VerifyPublicIp, settings.Astrill.AdapterFixup, settings.Astrill.CloseAppInTailscaleMode,
            settings.Tailscale.ExitNode.IsConfigured, settings.Tailscale.AllowLanAccess, settings.Tailscale.ManageTrayApp,
            _timings.PollInterval.TotalMilliseconds);
        if (rejection is not null)
        {
            var observed = await ObserveAsync(TraceKind.BeforeSwitch).ConfigureAwait(false);
            _store.SetState(new FailedState(target, "Setup", rejection.Reason!, null, false));
            return rejection with { Final = ModeClassifier.ConfirmedMode(observed) };
        }

        // The stored preference can be stale after a reboot or a manual VPN change.
        started = _time.GetTimestamp();
        var before = await _probe.CaptureAsync(ct).ConfigureAwait(false);
        _logger.LogSnapshot(TraceKind.BeforeSwitch, before, Elapsed(started));
        if (!before.IsComplete && target != VpnMode.Direct)
        {
            var problem = ModeClassifier.Classify(before).Reason;
            _store.SetSystem(before);
            _store.SetState(new FailedState(target, "Check current connection", problem, null, false));
            return new SwitchResult(SwitchOutcome.Rejected, target, null, false, problem);
        }
        previous = ModeClassifier.Classify(before).Mode switch
        {
            EffectiveMode.Astrill => VpnMode.Astrill,
            EffectiveMode.Tailscale => VpnMode.Tailscale,
            EffectiveMode.Direct when origin != SwitchOrigin.Repair => VpnMode.Direct,
            _ => previous,
        };
        var restore = settings;
        if (previous == VpnMode.Tailscale && before.Tailscale.Status?.ActiveExitNodePeer is { } peer)
        {
            restore = settings with { Tailscale = settings.Tailscale with { ExitNode = ExitNodeResolver.ToSetting(peer) } };
        }

        _logger.LogInformation("Switching {Previous} -> {Target} ({Origin})", previous, target, origin);
        var run = await RunPlanAsync(target, previous, settings, PlanPurpose.Forward, ct).ConfigureAwait(false);
        if (run.Succeeded)
        {
            if (target == VpnMode.Tailscale && settings.Tailscale.ExitNode.Id.Length == 0 &&
                _store.Current.System?.Tailscale.Status?.ActiveExitNodePeer is { } selected &&
                _settings.Current.Tailscale.ExitNode == settings.Tailscale.ExitNode)
            {
                var current = _settings.Current;
                _settings.Save(current with { Tailscale = current.Tailscale with { ExitNode = ExitNodeResolver.ToSetting(selected) } });
            }
            Commit(previous, target, run.Verified, "Succeeded");
            return new SwitchResult(SwitchOutcome.Succeeded, target, target, run.Verified);
        }

        if (run.Cancelled)
        {
            var back = _cancelToDirect ? VpnMode.Direct : previous;
            _logger.LogInformation("{Event} cancellation at {FailedStage}. Returning to {Destination}",
                TraceKind.Recovery, run.FailedStage, back);
            var rollback = await RunPlanAsync(back, target, restore, PlanPurpose.Rollback, CancellationToken.None).ConfigureAwait(false);
            if (rollback.Succeeded)
            {
                Commit(target, back, rollback.Verified, "Cancelled");
                return new SwitchResult(SwitchOutcome.Cancelled, target, back, rollback.Verified, "Switch cancelled.");
            }

            return await LeaveOnDirectAsync(target, previous, "Switch cancelled.", rollback.FailedStage, settings, returnAttempted: true)
                .ConfigureAwait(false);
        }

        var reason = run.Reason ?? "The switch failed.";
        // Stage one can fail after the exit node was cleared or the Astrill toggle succeeded.
        // Do not disturb a working VPN or start another one when shutdown never took effect.
        var lostPrevious = ModeClassifier.ConfirmedMode(before) switch
        {
            VpnMode.Astrill => run.After is { IsComplete: true, Astrill.Phase: TunnelPhase.Disconnected },
            VpnMode.Tailscale => run.After is { IsComplete: true } after &&
                (!after.Tailscale.ServiceActive || after.Tailscale.Backend == TailscaleBackend.Stopped || after.Tailscale.ExitNode == null),
            _ => false,
        };
        if ((run.FailedStageIndex == 0 && !lostPrevious) || (previous == target && target != VpnMode.Tailscale))
        {
            _logger.LogWarning("{Event} no rollback. Initial stage={InitialStage}, same mode={SameMode}",
                TraceKind.Recovery, run.FailedStageIndex == 0, previous == target);
            Fail(new FailedState(target, run.FailedStage!, reason, null, false), previous, target);
            return new SwitchResult(SwitchOutcome.Failed, target, run.Observed, false, reason, run.FailedStage);
        }

        if (settings.Switching.OnFailure == FailurePolicy.ReturnToPrevious &&
            (previous != target || restore.Tailscale.ExitNode.Id != settings.Tailscale.ExitNode.Id))
        {
            _logger.LogWarning("{Event} hard failure at {FailedStage}. Returning to {Destination}",
                TraceKind.Recovery, run.FailedStage, previous);
            var rollback = await RunPlanAsync(previous, target, restore, PlanPurpose.Rollback, CancellationToken.None).ConfigureAwait(false);
            if (rollback.Succeeded)
            {
                Commit(target, previous, rollback.Verified, $"Returned: {reason}");
                _store.SetState(new FailedState(target, run.FailedStage!, reason, previous, false));
                return new SwitchResult(SwitchOutcome.ReturnedToPrevious, target, previous, rollback.Verified, reason, run.FailedStage);
            }

            return await LeaveOnDirectAsync(target, previous, reason, run.FailedStage, settings, returnAttempted: true)
                .ConfigureAwait(false);
        }

        return await LeaveOnDirectAsync(target, previous, reason, run.FailedStage, settings, returnAttempted: false)
            .ConfigureAwait(false);
    }

    private async Task<SwitchResult?> CheckPreconditionsAsync(VpnMode target, AppSettings settings, CancellationToken ct)
    {
        switch (target)
        {
            case VpnMode.Astrill:
                var astrill = await _ports.Astrill.ProbeAsync(ct).ConfigureAwait(false);
                return astrill.Installed
                    ? null
                    : new SwitchResult(SwitchOutcome.Rejected, target, target, false, "Astrill isn't installed.");
            case VpnMode.Tailscale:
                if (!_ports.Tailscale.IsInstalled)
                {
                    return new SwitchResult(SwitchOutcome.Rejected, target, target, false, "Tailscale isn't installed.");
                }

                return settings.Tailscale.ExitNode.IsConfigured
                    ? null
                    : new SwitchResult(SwitchOutcome.NeedsExitNode, target, target, false, "Pick an exit node first.");
            default:
                return null;
        }
    }

    private async Task<SwitchResult> LeaveOnDirectAsync(
        VpnMode target, VpnMode previous, string reason, string? failedStage, AppSettings settings, bool returnAttempted)
    {
        _logger.LogWarning("{Event} falling back to Direct. Return attempted={ReturnAttempted}", TraceKind.Recovery, returnAttempted);
        var direct = await RunPlanAsync(VpnMode.Direct, target, settings, PlanPurpose.DirectFallback, CancellationToken.None).ConfigureAwait(false);
        if (direct.Succeeded)
        {
            Commit(target, VpnMode.Direct, direct.Verified, $"Left on Direct: {reason}");
            _store.SetState(new FailedState(target, failedStage ?? "", reason, VpnMode.Direct, returnAttempted && previous != VpnMode.Direct));
            return new SwitchResult(SwitchOutcome.Failed, target, VpnMode.Direct, direct.Verified, reason, failedStage);
        }

        Fail(new FailedState(target, failedStage ?? "", reason, null, true), previous, target);
        return new SwitchResult(SwitchOutcome.Failed, target, direct.Observed, false, reason, failedStage);
    }

    private void Commit(VpnMode from, VpnMode mode, bool verified, string outcome)
    {
        var now = _time.GetUtcNow();
        var ip = _publicIp.Latest;
        _stateFile.Update(s =>
        {
            var next = s with
            {
                DesiredMode = mode,
                ModeSince = now,
                LastSwitch = new SwitchRecord(from, mode, now, outcome),
            };
            return ip is not null && verified ? next.WithIp(mode, ip) : next;
        });
        _store.SetDesired(mode, now);
        _store.SetPublicIp(ip);
        _store.SetDrift(null);
        _store.SetState(new IdleState(mode, verified));
    }

    private void Fail(FailedState state, VpnMode desired, VpnMode target)
    {
        var now = _time.GetUtcNow();
        _stateFile.Update(s => s with { LastSwitch = new SwitchRecord(desired, target, now, $"Failed: {state.Reason}") });
        _store.SetState(state);
    }

    private double Elapsed(long start) => Math.Round(_time.GetElapsedTime(start).TotalMilliseconds, 2);

    private async Task<SystemSnapshot> ObserveAsync(TraceKind kind = TraceKind.AfterPlan)
    {
        var start = _time.GetTimestamp();
        SystemSnapshot snapshot;
        try
        {
            snapshot = await _probe.CaptureAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Event} could not capture the final connection", TraceKind.ProbeFailed);
            snapshot = new SystemSnapshot(_time.GetUtcNow(), TailscaleState.Absent, AstrillState.Absent,
                RouteState.Offline, null, ["connection"]);
        }
        _logger.LogSnapshot(kind, snapshot, Elapsed(start));
        _store.SetSystem(snapshot);
        return snapshot;
    }

    private async Task<PlanRun> RunPlanAsync(VpnMode target, VpnMode from, AppSettings settings, PlanPurpose purpose, CancellationToken ct)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object> { ["Plan"] = purpose, ["Destination"] = target });
        var start = _time.GetTimestamp();
        _logger.LogInformation("{Event} {Plan} from {From} to {Destination}", TraceKind.PlanStarted, purpose, from, target);
        var result = await ExecutePlanAsync(target, from, settings, purpose != PlanPurpose.Forward, ct).ConfigureAwait(false);
        if (!result.Succeeded && !result.Cancelled && result.After is null)
            result = result with { After = await ObserveAsync().ConfigureAwait(false) };
        _logger.Log(result.Succeeded || result.Cancelled ? LogLevel.Information : LogLevel.Warning,
            "{Event} {Plan} to {Destination} in {ElapsedMs:0.0} ms. Succeeded={Succeeded}, cancelled={Cancelled}, " +
            "verified={Verified}, failed stage={FailedStage}, reason={Reason}",
            TraceKind.PlanFinished, purpose, target, Elapsed(start), result.Succeeded, result.Cancelled, result.Verified,
            result.FailedStage, result.Reason);
        return result;
    }

    private async Task<PlanRun> ExecutePlanAsync(VpnMode target, VpnMode from, AppSettings settings, bool isRollback, CancellationToken ct)
    {
        _publicIp.Set(null);
        var plan = _plans.Build(target, settings, ip => _publicIp.Set(ip));
        var progress = plan.Stages
            .Select(s => new StageProgress(s.Title, StageStatus.Pending, null, null, null))
            .ToArray();
        var startedAt = _time.GetUtcNow();
        var verified = settings.Switching.VerifyPublicIp;

        void Publish() => _store.SetState(new SwitchingState(target, from, progress.ToArray(), startedAt, !isRollback, isRollback));

        for (var i = 0; i < plan.Stages.Count; i++)
        {
            var stage = plan.Stages[i];
            using var stageScope = _logger.BeginScope(new Dictionary<string, object> { ["StageIndex"] = i + 1, ["StageName"] = stage.Title });
            var stageClock = _time.GetTimestamp();
            _logger.LogInformation("{Event} {StageName} ({StageIndex}/{StageCount}), {StepCount} steps",
                TraceKind.StageStarted, stage.Title, i + 1, plan.Stages.Count, stage.Steps.Count);
            var stageStart = _time.GetUtcNow();
            progress[i] = progress[i] with { Status = StageStatus.Running, StartedAt = stageStart };
            Publish();
            if (i == 0) _store.SetPublicIp(null);

            void EndStage(StageStatus status, string? detail = null)
            {
                var duration = Elapsed(stageClock);
                progress[i] = progress[i] with { Status = status, Duration = TimeSpan.FromMilliseconds(duration), Detail = detail };
                _logger.Log(status == StageStatus.Failed ? LogLevel.Warning : LogLevel.Information,
                    "{Event} {StageName} {StageStatus} in {ElapsedMs:0.0} ms",
                    TraceKind.StageFinished, stage.Title, status, duration);
                Publish();
            }

            for (var j = 0; j < stage.Steps.Count; j++)
            {
                var step = stage.Steps[j];
                if (ct.IsCancellationRequested)
                {
                    EndStage(StageStatus.Cancelled);
                    return PlanRun.Cancel(i, stage.Title);
                }

                progress[i] = progress[i] with { Detail = step.Title };
                Publish();

                var run = await RunStepAsync(step, j + 1, ct).ConfigureAwait(false);
                if (run.Outcome == StepOutcome.Cancelled || ct.IsCancellationRequested)
                {
                    EndStage(StageStatus.Cancelled);
                    return PlanRun.Cancel(i, stage.Title);
                }

                if (run.Outcome == StepOutcome.Failed)
                {
                    if (step.Severity == StepSeverity.Soft)
                    {
                        verified = false;
                        continue;
                    }

                    if (step.Severity == StepSeverity.BestEffort)
                    {
                        continue;
                    }

                    EndStage(StageStatus.Failed, run.Reason);
                    return PlanRun.Fail(i, stage.Title, run.Reason);
                }
            }

            EndStage(StageStatus.Done);
        }

        var after = await ObserveAsync().ConfigureAwait(false);
        var observed = ModeClassifier.Classify(after);
        if (observed.Mode != ModeText.ToEffective(target)
            || (target == VpnMode.Astrill && after.Astrill.Phase != TunnelPhase.Connected)
            || (target == VpnMode.Tailscale && (after.Tailscale.Status is not { ExitNode.Online: true } status
                || !ExitNodeResolver.IsActive(status, settings.Tailscale.ExitNode))))
        {
            return PlanRun.Fail(plan.Stages.Count - 1, "Verify", $"Final VPN check failed. {observed.Reason}") with { After = after };
        }
        return ct.IsCancellationRequested ? PlanRun.Cancel(plan.Stages.Count - 1, "Verify") : PlanRun.Success(verified);
    }

    private async Task<StepRun> RunStepAsync(ISwitchStep step, int index, CancellationToken userCt)
    {
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["StepIndex"] = index, ["StepName"] = step.LogTitle, ["Severity"] = step.Severity,
        });
        var started = _time.GetTimestamp();
        _logger.LogDebug("{Event} {StepName}, severity={Severity}, timeout={TimeoutMs} ms",
            TraceKind.StepStarted, step.LogTitle, step.Severity, step.Timeout.TotalMilliseconds);
        using var deadline = new Deadline(_time, step.Timeout);
        _currentDeadline = deadline;
        var attempts = 0;
        var phase = StepPhase.Check;
        var action = StepAction.None;
        string? lastDetail = null;

        StepRun Finish(StepRun result, bool timedOut = false)
        {
            _logger.Log(result.Outcome == StepOutcome.Failed ? LogLevel.Warning : LogLevel.Information,
                "{Event} {StepName} ({Severity}) {Outcome} in {ElapsedMs:0.0} ms. Action={Action}, phase={Phase}, " +
                "checks={Attempts}, timed out={TimedOut}, reason={Reason}",
                TraceKind.StepFinished, step.LogTitle, step.Severity, result.Outcome, Elapsed(started), action, phase, attempts, timedOut, result.Reason);
            return result;
        }

        try
        {
            var checkStart = _time.GetTimestamp();
            var satisfied = await WithDeadline(step.IsSatisfiedAsync, deadline).ConfigureAwait(false);
            action = satisfied ? StepAction.Skipped : step.HasAction ? StepAction.Apply : StepAction.VerifyOnly;
            _logger.LogDebug("{Event} {StepName} in {ElapsedMs:0.0} ms. Already satisfied={Satisfied}, action={Action}",
                TraceKind.CheckFinished, step.LogTitle, Elapsed(checkStart), satisfied, action);

            if (action == StepAction.Apply)
            {
                phase = StepPhase.Apply;
                _logger.LogDebug("{Event} {StepName}", TraceKind.ApplyStarted, step.LogTitle);
                var applyStart = _time.GetTimestamp();
                await WithDeadline(async t => { await step.ApplyAsync(t).ConfigureAwait(false); return true; }, deadline)
                    .ConfigureAwait(false);
                _logger.LogDebug("{Event} {StepName} in {ElapsedMs:0.0} ms", TraceKind.ApplyFinished, step.LogTitle, Elapsed(applyStart));
            }

            phase = StepPhase.Verify;
            while (true)
            {
                var verifyStart = _time.GetTimestamp();
                attempts++;
                StepCheck check;
                try
                {
                    check = await WithDeadline(step.VerifyAsync, deadline).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not (StepFailedException or TimeoutException))
                {
                    _logger.LogDebug(ex, "{Event} transient verification error for {StepName} on attempt {Attempt}",
                        TraceKind.StepError, step.LogTitle, attempts);
                    check = StepCheck.Fail(ex.Message);
                }

                _logger.LogDebug("{Event} {StepName} attempt {Attempt} in {ElapsedMs:0.0} ms. Passed={Passed}, detail={Detail}",
                    TraceKind.Verification, step.LogTitle, attempts, Elapsed(verifyStart), check.Ok, check.Detail);
                if (check.Ok) return Finish(StepRun.Ok);
                lastDetail = check.Detail;
                if (deadline.Expired) return Finish(StepRun.Failed(lastDetail ?? $"{step.Title} timed out."), timedOut: true);

                try
                {
                    await Task.Delay(_timings.PollInterval, _time, userCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return Finish(StepRun.Cancelled);
                }
            }
        }
        catch (TimeoutException ex)
        {
            _logger.LogDebug(ex, "{Event} timeout during {Phase} of {StepName}, attempt {Attempt}", TraceKind.StepError, phase, step.LogTitle, attempts);
            return Finish(StepRun.Failed(lastDetail ?? $"{step.Title} timed out."), timedOut: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Event} failure during {Phase} of {StepName}, attempt {Attempt}", TraceKind.StepError, phase, step.LogTitle, attempts);
            return Finish(StepRun.Failed(ex.Message));
        }
        finally
        {
            _currentDeadline = null;
        }
    }

    private enum StepPhase { Check, Apply, Verify }
    private enum StepAction { None, Skipped, Apply, VerifyOnly }

    private static async Task<T> WithDeadline<T>(Func<CancellationToken, Task<T>> action, Deadline deadline)
    {
        try
        {
            return await action(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.Token.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private void OnSuspending(object? sender, EventArgs e)
    {
        _currentDeadline?.Pause();
        _logger.LogInformation("{Event} pausing deadline for {SwitchId}", TraceKind.Suspended, _active?.Id);
    }

    private void OnResumed(object? sender, EventArgs e)
    {
        _currentDeadline?.Resume(_timings.ResumeGrace);
        _logger.LogInformation("{Event} resuming switch {SwitchId}, grace={GraceMs} ms",
            TraceKind.Resumed, _active?.Id, _timings.ResumeGrace.TotalMilliseconds);
    }

    private enum StepOutcome
    {
        Ok,
        Failed,
        Cancelled,
    }

    private readonly record struct StepRun(StepOutcome Outcome, string? Reason)
    {
        public static StepRun Ok => new(StepOutcome.Ok, null);

        public static StepRun Cancelled => new(StepOutcome.Cancelled, null);

        public static StepRun Failed(string reason) => new(StepOutcome.Failed, reason);
    }

    private sealed record PlanRun(bool Succeeded, bool Cancelled, bool Verified, int FailedStageIndex, string? FailedStage, string? Reason)
    {
        public SystemSnapshot? After { get; init; }
        public VpnMode? Observed => After is null ? null : ModeClassifier.ConfirmedMode(After);

        public static PlanRun Success(bool verified) => new(true, false, verified, -1, null, null);

        public static PlanRun Fail(int stage, string title, string? reason) => new(false, false, false, stage, title, reason);

        public static PlanRun Cancel(int stage, string title) => new(false, true, false, stage, title, "Cancelled");
    }
}
