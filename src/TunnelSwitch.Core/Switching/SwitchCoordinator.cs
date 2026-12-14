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
    VpnMode Final,
    bool Verified,
    string? Reason = null,
    string? FailedStage = null)
{
    public bool Succeeded => Outcome == SwitchOutcome.Succeeded;
}

/// <summary>
/// Runs one plan at a time and applies the failure policy: a stage 1 failure is reported as is,
/// a later hard failure returns to the previous mode, and if that also fails the machine is left
/// on Direct with a warning.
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
    private CancellationTokenSource? _active;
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
    public IDisposable? TryBeginMaintenance() => _gate.Wait(0) ? new Lease(_gate) : null;

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _held = gate;
        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Release();
    }

    public async Task<SwitchResult> SwitchAsync(VpnMode target, SwitchOrigin origin = SwitchOrigin.User, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new SwitchResult(SwitchOutcome.Busy, target, _store.Current.Desired, false, "Another switch is in progress.");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        _active = cts;
        _cancelToDirect = false;
        SwitchResult result;
        try
        {
            result = await RunAsync(target, origin, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            result = new SwitchResult(SwitchOutcome.Cancelled, target, _store.Current.Desired, false, "Switch cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Switch to {Target} could not finish", target);
            _store.SetState(new FailedState(target, "Switch", ex.Message, null, false));
            result = new SwitchResult(SwitchOutcome.Failed, target, _store.Current.Desired, false, ex.Message);
        }
        finally
        {
            _active = null;
            _gate.Release();
        }

        _logger.LogInformation("Switch to {Target} ({Origin}) finished: {Outcome} on {Final}, verified={Verified}, reason={Reason}",
            target, origin, result.Outcome, result.Final, result.Verified, result.Reason);
        Completed?.Invoke(this, result);
        return result;
    }

    /// <summary>Stops the running switch after its current atomic step and returns to the previous mode.</summary>
    public void Cancel(bool toDirect = false)
    {
        _cancelToDirect = toDirect;
        try
        {
            _active?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task ShutdownAsync(TimeSpan wait)
    {
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (await _gate.WaitAsync(wait).ConfigureAwait(false))
        {
            _gate.Release();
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

        var rejection = await CheckPreconditionsAsync(target, settings, ct).ConfigureAwait(false);
        if (rejection is not null)
        {
            _store.SetState(new FailedState(target, "Setup", rejection.Reason!, null, false));
            return rejection with { Final = previous };
        }

        // The stored preference can be stale after a reboot or a manual VPN change.
        var before = await _probe.CaptureAsync(ct).ConfigureAwait(false);
        if (!before.IsComplete && target != VpnMode.Direct)
        {
            var problem = ModeClassifier.Classify(before).Reason;
            _store.SetState(new FailedState(target, "Check current connection", problem, null, false));
            return new SwitchResult(SwitchOutcome.Rejected, target, previous, false, problem);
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
        var run = await RunPlanAsync(target, previous, settings, isRollback: false, ct).ConfigureAwait(false);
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
            var rollback = await RunPlanAsync(back, target, restore, isRollback: true, CancellationToken.None).ConfigureAwait(false);
            if (rollback.Succeeded)
            {
                Commit(target, back, rollback.Verified, "Cancelled");
                return new SwitchResult(SwitchOutcome.Cancelled, target, back, rollback.Verified, "Switch cancelled.");
            }

            return await LeaveOnDirectAsync(target, previous, "Switch cancelled.", rollback.FailedStage, settings, returnAttempted: true)
                .ConfigureAwait(false);
        }

        var reason = run.Reason ?? "The switch failed.";
        if (run.FailedStageIndex == 0 || (previous == target && target != VpnMode.Tailscale))
        {
            Fail(new FailedState(target, run.FailedStage!, reason, null, false), previous, target);
            return new SwitchResult(SwitchOutcome.Failed, target, previous, false, reason, run.FailedStage);
        }

        if (settings.Switching.OnFailure == FailurePolicy.ReturnToPrevious &&
            (previous != target || restore.Tailscale.ExitNode.Id != settings.Tailscale.ExitNode.Id))
        {
            var rollback = await RunPlanAsync(previous, target, restore, isRollback: true, CancellationToken.None).ConfigureAwait(false);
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
        var direct = await RunPlanAsync(VpnMode.Direct, target, settings, isRollback: true, CancellationToken.None).ConfigureAwait(false);
        if (direct.Succeeded)
        {
            Commit(target, VpnMode.Direct, direct.Verified, $"Left on Direct: {reason}");
            _store.SetState(new FailedState(target, failedStage ?? "", reason, VpnMode.Direct, returnAttempted && previous != VpnMode.Direct));
            return new SwitchResult(SwitchOutcome.Failed, target, VpnMode.Direct, direct.Verified, reason, failedStage);
        }

        Fail(new FailedState(target, failedStage ?? "", reason, null, true), previous, target);
        return new SwitchResult(SwitchOutcome.Failed, target, previous, false, reason, failedStage);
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

    private async Task<PlanRun> RunPlanAsync(VpnMode target, VpnMode from, AppSettings settings, bool isRollback, CancellationToken ct)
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
            var stageStart = _time.GetUtcNow();
            progress[i] = progress[i] with { Status = StageStatus.Running, StartedAt = stageStart };
            Publish();
            if (i == 0) _store.SetPublicIp(null);

            foreach (var step in stage.Steps)
            {
                if (ct.IsCancellationRequested)
                {
                    progress[i] = progress[i] with { Status = StageStatus.Cancelled, Duration = _time.GetUtcNow() - stageStart };
                    Publish();
                    return PlanRun.Cancel(i, stage.Title);
                }

                progress[i] = progress[i] with { Detail = step.Title };
                Publish();

                var run = await RunStepAsync(step, ct).ConfigureAwait(false);
                if (run.Outcome == StepOutcome.Cancelled || ct.IsCancellationRequested)
                {
                    progress[i] = progress[i] with { Status = StageStatus.Cancelled, Duration = _time.GetUtcNow() - stageStart };
                    Publish();
                    return PlanRun.Cancel(i, stage.Title);
                }

                if (run.Outcome == StepOutcome.Failed)
                {
                    _logger.LogWarning("Step '{Step}' ({Severity}) failed: {Reason}", step.Title, step.Severity, run.Reason);
                    if (step.Severity == StepSeverity.Soft)
                    {
                        verified = false;
                        continue;
                    }

                    if (step.Severity == StepSeverity.BestEffort)
                    {
                        continue;
                    }

                    progress[i] = progress[i] with
                    {
                        Status = StageStatus.Failed,
                        Duration = _time.GetUtcNow() - stageStart,
                        Detail = run.Reason,
                    };
                    Publish();
                    return PlanRun.Fail(i, stage.Title, run.Reason);
                }
            }

            progress[i] = progress[i] with
            {
                Status = StageStatus.Done,
                Duration = _time.GetUtcNow() - stageStart,
                Detail = null,
            };
            Publish();
        }

        var after = await _probe.CaptureAsync(CancellationToken.None).ConfigureAwait(false);
        _store.SetSystem(after);
        var observed = ModeClassifier.Classify(after);
        if (observed.Mode != ModeText.ToEffective(target)
            || (target == VpnMode.Astrill && after.Astrill.Phase != TunnelPhase.Connected)
            || (target == VpnMode.Tailscale && (after.Tailscale.Status is not { ExitNode.Online: true } status
                || !ExitNodeResolver.IsActive(status, settings.Tailscale.ExitNode))))
        {
            return PlanRun.Fail(plan.Stages.Count - 1, "Verify", $"Final VPN check failed. {observed.Reason}");
        }
        return ct.IsCancellationRequested ? PlanRun.Cancel(plan.Stages.Count - 1, "Verify") : PlanRun.Success(verified);
    }

    private async Task<StepRun> RunStepAsync(ISwitchStep step, CancellationToken userCt)
    {
        using var deadline = new Deadline(_time, step.Timeout);
        _currentDeadline = deadline;
        try
        {
            bool satisfied;
            try
            {
                satisfied = await WithDeadline(step.IsSatisfiedAsync, deadline).ConfigureAwait(false);
            }
            catch (StepFailedException ex)
            {
                return StepRun.Failed(ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not check '{Step}'", step.Title);
                return StepRun.Failed(ex.Message);
            }

            if (!satisfied)
            {
                try
                {
                    await WithDeadline(async t => { await step.ApplyAsync(t).ConfigureAwait(false); return true; }, deadline)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return StepRun.Failed($"{step.Title} timed out.");
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Step '{Step}' threw while applying", step.Title);
                    return StepRun.Failed(ex.Message);
                }
            }

            string? lastDetail = null;
            while (true)
            {
                StepCheck check;
                try
                {
                    check = await WithDeadline(step.VerifyAsync, deadline).ConfigureAwait(false);
                }
                catch (StepFailedException ex)
                {
                    return StepRun.Failed(ex.Message);
                }
                catch (TimeoutException)
                {
                    return StepRun.Failed(lastDetail ?? $"{step.Title} timed out.");
                }
                catch (Exception ex)
                {
                    check = StepCheck.Fail(ex.Message);
                }

                if (check.Ok)
                {
                    return StepRun.Ok;
                }

                lastDetail = check.Detail;
                if (deadline.Expired)
                {
                    return StepRun.Failed(lastDetail ?? $"{step.Title} timed out.");
                }

                try
                {
                    await Task.Delay(_timings.PollInterval, _time, userCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return StepRun.Cancelled;
                }
            }
        }
        finally
        {
            _currentDeadline = null;
        }
    }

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

    private void OnSuspending(object? sender, EventArgs e) => _currentDeadline?.Pause();

    private void OnResumed(object? sender, EventArgs e) => _currentDeadline?.Resume(_timings.ResumeGrace);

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
        public static PlanRun Success(bool verified) => new(true, false, verified, -1, null, null);

        public static PlanRun Fail(int stage, string title, string? reason) => new(false, false, false, stage, title, reason);

        public static PlanRun Cancel(int stage, string title) => new(false, true, false, stage, title, "Cancelled");
    }
}
