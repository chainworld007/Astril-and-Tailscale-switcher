using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Monitoring;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.App.Hosting;

/// <summary>
/// Polls local state every 1 s while switching, 5 s with the window open and 15 s in the tray, and at
/// once after a network change. Feeds the watchdog. The public IP is fetched only after a network
/// change or on request, never on the timer.
/// </summary>
public sealed class SnapshotPoller(
    ISystemProbe probe,
    StateStore store,
    SwitchCoordinator coordinator,
    Watchdog watchdog,
    ISettingsStore settings,
    IStateFile stateFile,
    INetworkEvents network,
    IPowerEvents power,
    IPublicIpProbe publicIpProbe,
    PublicIpCache publicIpCache,
    ILogger<SnapshotPoller> logger) : BackgroundService
{
    private static readonly TimeSpan AutoRepairCooldown = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _wake = new(0);
    private volatile bool _windowVisible;
    private int _ipRequested = settings.Current.Switching.VerifyPublicIp ? 1 : 0;
    private int _networkVersion;
    private DateTimeOffset _lastAutoRepair = DateTimeOffset.MinValue;

    public bool WindowVisible
    {
        get => _windowVisible;
        set
        {
            _windowVisible = value;
            if (value)
            {
                Wake();
            }
        }
    }

    public void Wake() => _wake.Release();

    public Task RefreshPublicIpAsync()
    {
        Interlocked.Exchange(ref _ipRequested, 1);
        Wake();
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        network.NetworkChanged += OnNetworkChanged;
        power.Resumed += OnResumed;
        coordinator.Completed += OnSwitchCompleted;
        settings.Changed += OnSettingsChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
                var interval = coordinator.IsBusy ? TimeSpan.FromSeconds(1)
                    : _windowVisible ? TimeSpan.FromSeconds(5)
                    : TimeSpan.FromSeconds(15);
                await _wake.WaitAsync(interval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            network.NetworkChanged -= OnNetworkChanged;
            power.Resumed -= OnResumed;
            coordinator.Completed -= OnSwitchCompleted;
            settings.Changed -= OnSettingsChanged;
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var version = Volatile.Read(ref _networkVersion);
        var start = Stopwatch.GetTimestamp();
        SystemSnapshot snapshot;
        try
        {
            snapshot = await probe.CaptureAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Event} snapshot failed after {ElapsedMs:0.0} ms",
                TraceKind.ProbeFailed, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return;
        }

        if (version != Volatile.Read(ref _networkVersion)) return;
        var previous = store.Current.System;
        if (!coordinator.IsBusy && previous != null &&
            (snapshot.Route.Egress != previous.Route.Egress || snapshot.Tailscale.ExitNode?.Id != previous.Tailscale.ExitNode?.Id))
        {
            publicIpCache.Set(null);
            snapshot = snapshot with { PublicIp = null };
        }

        if (previous == null || HasChanged(previous, snapshot))
            logger.LogSnapshot(TraceKind.ProbeChanged, snapshot, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        store.SetSystem(snapshot);
        RememberExitNodes(snapshot);
        await EvaluateDriftAsync(snapshot, ct).ConfigureAwait(false);
        if (!coordinator.IsBusy && snapshot.IsComplete && snapshot.Route.HasPhysicalDefaultRoute
            && Interlocked.Exchange(ref _ipRequested, 0) != 0)
        {
            var ip = await publicIpProbe.ProbeAsync(ct).ConfigureAwait(false);
            if (coordinator.IsBusy || version != Volatile.Read(ref _networkVersion)) return;
            publicIpCache.Set(ip);
            store.SetPublicIp(ip);
        }
    }

    // Ignore sample times and new list instances when all observed VPN state stayed the same.
    private static bool HasChanged(SystemSnapshot before, SystemSnapshot after)
    {
        var a = before.Tailscale;
        var b = after.Tailscale;
        return before.Astrill != after.Astrill ||
            a.Installed != b.Installed || a.Service != b.Service || a.StartType != b.StartType ||
            a.StartupShortcutPresent != b.StartupShortcutPresent || a.TrayAppRunning != b.TrayAppRunning ||
            a.Backend != b.Backend || a.ExitNode?.Id != b.ExitNode?.Id || a.ExitNode?.Online != b.ExitNode?.Online ||
            a.Status?.Health.Count != b.Status?.Health.Count || a.Status?.ExitNodeOptions.Count() != b.Status?.ExitNodeOptions.Count() ||
            before.Route.Egress != after.Route.Egress || before.Route.HasPhysicalDefaultRoute != after.Route.HasPhysicalDefaultRoute ||
            !before.Route.Targets.SequenceEqual(after.Route.Targets) || !before.ProbeErrors.SequenceEqual(after.ProbeErrors);
    }

    private async Task EvaluateDriftAsync(SystemSnapshot snapshot, CancellationToken ct)
    {
        var current = store.Current;
        if (coordinator.IsBusy || !settings.Current.Watchdog.Enabled
            || current.State is SwitchingState or CountdownState or WaitingForNetworkState or AwaitingModeChoiceState)
        {
            store.SetDrift(null);
            return;
        }

        var drift = watchdog.Evaluate(current.Desired, snapshot, current.Effective ?? Core.Classification.ModeClassifier.Classify(snapshot),
            settings.Current.Tailscale.ExitNode);
        if (current.Drift?.Kind != drift?.Kind)
            logger.LogInformation("{Event} previous={PreviousDrift}, current={Drift}, desired={Desired}",
                TraceKind.DriftChanged, current.Drift?.Kind, drift?.Kind, current.Desired);
        store.SetDrift(drift);

        if (drift is { Kind: DriftKind.TailscaleAutostartReturned or DriftKind.AstrillDropped or DriftKind.Mixed }
            && stateFile.Current.ModeSince != null
            && settings.Current.Watchdog.AutoRepair
            && DateTimeOffset.UtcNow - _lastAutoRepair > AutoRepairCooldown)
        {
            _lastAutoRepair = DateTimeOffset.UtcNow;
            logger.LogInformation("Auto-repairing drift {Kind}", drift.Kind);
            _ = coordinator.SwitchAsync(current.Desired, SwitchOrigin.Repair, ct);
        }
    }

    private void RememberExitNodes(SystemSnapshot snapshot)
    {
        if (snapshot.Tailscale.Status is not { Backend: TailscaleBackend.Running } status)
        {
            return;
        }

        var options = status.ExitNodeOptions.Select(ExitNodeResolver.ToSetting).ToArray();
        if (options.Length == 0 || options.SequenceEqual(stateFile.Current.KnownExitNodes))
        {
            return;
        }

        try
        {
            stateFile.Update(s => s with { KnownExitNodes = options });
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not cache the exit node list");
        }
    }

    private void OnSettingsChanged(object? sender, AppSettings value)
    {
        if (value.Switching.VerifyPublicIp) return;
        Interlocked.Increment(ref _networkVersion);
        Interlocked.Exchange(ref _ipRequested, 0);
        publicIpCache.Set(null);
        store.SetPublicIp(null);
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        var version = Interlocked.Increment(ref _networkVersion);
        logger.LogDebug("{Event} revision={Revision}, busy={Busy}", TraceKind.NetworkChanged, version, coordinator.IsBusy);
        watchdog.NotifyDisturbance();
        if (!coordinator.IsBusy)
        {
            publicIpCache.Set(null);
            store.SetPublicIp(null);
            Interlocked.Exchange(ref _ipRequested, settings.Current.Switching.VerifyPublicIp ? 1 : 0);
        }
        Wake();
    }

    private void OnResumed(object? sender, EventArgs e) => OnNetworkChanged(sender, e);

    private void OnSwitchCompleted(object? sender, SwitchResult e)
    {
        Interlocked.Increment(ref _networkVersion);
        watchdog.Reset();
        Wake();
    }
}
