using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.Core.Monitoring;

public sealed record ReconcilerTimings
{
    public static ReconcilerTimings Default { get; } = new();

    public TimeSpan NetworkWait { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan NetworkPoll { get; init; } = TimeSpan.FromSeconds(1);

    public int CountdownSeconds { get; init; } = 5;

    public TimeSpan CountdownTick { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// At logon: waits for a network, then restores the chosen mode after a short countdown during
/// which the user can choose to stay direct (for captive portals).
/// </summary>
public sealed class StartupReconciler(
    ISystemProbe probe,
    SwitchCoordinator coordinator,
    StateStore store,
    ISettingsStore settings,
    IStateFile stateFile,
    INetworkEvents network,
    TimeProvider time,
    ReconcilerTimings timings,
    ILogger<StartupReconciler>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly TaskCompletionSource _stayDirect = NewSignal();
    private readonly TaskCompletionSource _abort = NewSignal();

    public void StayDirect() => _stayDirect.TrySetResult();

    /// <summary>Drops a pending restore because the user picked a mode themselves.</summary>
    public void Abort() => _abort.TrySetResult();

    public async Task<SwitchResult?> RunAsync(CancellationToken ct)
    {
        if (_abort.Task.IsCompleted) return null;
        if (stateFile.Current.ModeSince is null)
        {
            // Initial detection must never fall through to a restore, even with a missing or corrupt state file.
            SystemSnapshot first;
            try
            {
                first = await probe.CaptureAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Initial connection probe failed");
                if (!_abort.Task.IsCompleted) store.SetState(new AwaitingModeChoiceState());
                return null;
            }
            if (_abort.Task.IsCompleted) return null;
            store.SetSystem(first);
            if (ModeClassifier.ConfirmedMode(first) is not { } adopted)
            {
                _logger.LogWarning("Initial connection is uncertain. Waiting for an explicit mode selection");
                store.SetState(new AwaitingModeChoiceState());
                return null;
            }

            var now = time.GetUtcNow();
            _logger.LogInformation("First start: adopting the current mode {Mode} instead of switching", adopted);
            stateFile.Update(s => s with { DesiredMode = adopted, ModeSince = now });
            store.SetDesired(adopted, now);
            store.SetState(new IdleState(adopted, false));
            return null;
        }

        var target = ResolveTarget();
        store.SetDesired(target, stateFile.Current.ModeSince ?? time.GetUtcNow());

        var snapshot = await WaitForNetworkAsync(timings.NetworkWait, ct).ConfigureAwait(false);
        if (snapshot is null && !_abort.Task.IsCompleted && !_stayDirect.Task.IsCompleted)
        {
            _logger.LogInformation("No network after {Wait}; waiting quietly before restoring {Target}", timings.NetworkWait, target);
            store.SetState(new WaitingForNetworkState(target));
            snapshot = await WaitForNetworkAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }

        if (_abort.Task.IsCompleted) return null;
        if (_stayDirect.Task.IsCompleted)
        {
            return await coordinator.SwitchAsync(VpnMode.Direct, SwitchOrigin.Startup, ct).ConfigureAwait(false);
        }

        if (snapshot != null && ModeClassifier.ConfirmedMode(snapshot) == target &&
            (target != VpnMode.Tailscale || (snapshot.Tailscale.Status is { } status &&
                ExitNodeResolver.IsActive(status, settings.Current.Tailscale.ExitNode))))
        {
            _logger.LogInformation("Already on {Target} at startup", target);
            store.SetState(new IdleState(target, false));
            return null;
        }

        for (var left = timings.CountdownSeconds; left > 0; left--)
        {
            store.SetState(new CountdownState(target, left));
            var tick = Task.Delay(timings.CountdownTick, time, ct);
            var first = await Task.WhenAny(tick, _stayDirect.Task, _abort.Task).ConfigureAwait(false);
            if (_abort.Task.IsCompleted)
            {
                _logger.LogInformation("Startup restore dropped because the user picked a mode");
                return null;
            }

            if (first == _stayDirect.Task)
            {
                _logger.LogInformation("User chose to stay direct at startup");
                return await coordinator.SwitchAsync(VpnMode.Direct, SwitchOrigin.Startup, ct).ConfigureAwait(false);
            }

            await tick.ConfigureAwait(false);
        }

        if (_abort.Task.IsCompleted)
        {
            return null;
        }

        return await coordinator.SwitchAsync(target, SwitchOrigin.Startup, ct).ConfigureAwait(false);
    }

    private VpnMode ResolveTarget() => settings.Current.Startup.RestoreMode switch
    {
        RestoreMode.Direct => VpnMode.Direct,
        RestoreMode.Astrill => VpnMode.Astrill,
        RestoreMode.Tailscale => VpnMode.Tailscale,
        _ => stateFile.Current.DesiredMode,
    };

    private async Task<SystemSnapshot?> WaitForNetworkAsync(TimeSpan limit, CancellationToken ct)
    {
        var start = time.GetUtcNow();
        var changed = NewSignal();
        void OnChanged(object? sender, EventArgs e) => changed.TrySetResult();
        network.NetworkChanged += OnChanged;
        try
        {
            while (true)
            {
                changed = NewSignal();
                var snapshot = await probe.CaptureAsync(ct).ConfigureAwait(false);
                if (_abort.Task.IsCompleted || _stayDirect.Task.IsCompleted) return null;
                store.SetSystem(snapshot);
                if (snapshot.Route.HasPhysicalDefaultRoute)
                {
                    return snapshot;
                }

                if (limit != Timeout.InfiniteTimeSpan && time.GetUtcNow() - start >= limit)
                {
                    return null;
                }

                var interval = limit == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(30) : timings.NetworkPoll;
                await Task.WhenAny(changed.Task, _abort.Task, _stayDirect.Task, Task.Delay(interval, time, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            network.NetworkChanged -= OnChanged;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
