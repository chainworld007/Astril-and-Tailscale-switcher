using Microsoft.Extensions.Logging;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;

namespace TunnelSwitch.Core.Switching;

/// <summary>
/// Connects Astrill through its toggle hotkey. A toggle pressed at the wrong moment disconnects, so
/// the step never presses while a tunnel process exists and retries at most once.
/// </summary>
public sealed class AstrillConnectStep(
    IAstrillController astrill,
    IAstrillAdapter adapter,
    IRouteProbe routes,
    SwitchTimings timings,
    ILogger? logger = null) : ISwitchStep
{
    public string Title => "Connect Astrill";

    public TimeSpan Timeout => timings.Seconds(45);

    public StepSeverity Severity => StepSeverity.Hard;

    public async Task<bool> IsSatisfiedAsync(CancellationToken ct) =>
        (await astrill.ProbeAsync(ct).ConfigureAwait(false)).TunnelRunning;

    public async Task ApplyAsync(CancellationToken ct)
    {
        if (await TransitionStartedAsync(ct).ConfigureAwait(false))
        {
            logger?.LogDebug("Astrill transition already detected. Skipping the toggle");
            return;
        }
        logger?.LogDebug("{Event} connect attempt {Attempt}", TraceKind.HotkeyAttempt, 1);
        await astrill.PressToggleAsync(ct).ConfigureAwait(false);
        if (await WaitForTunnelAsync(timings.Seconds(15), ct).ConfigureAwait(false))
        {
            return;
        }

        if (!await TransitionStartedAsync(ct).ConfigureAwait(false))
        {
            logger?.LogWarning("{Event} no Astrill tunnel or route after {DelayMs} ms. Connect attempt {Attempt}",
                TraceKind.Retry, timings.Seconds(15).TotalMilliseconds, 2);
            await astrill.PressToggleAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> TransitionStartedAsync(CancellationToken ct)
    {
        var process = await astrill.ProbeAsync(ct).ConfigureAwait(false);
        if (!process.AppRunning) throw new StepFailedException("Open Astrill before sending its hotkey.");
        if (process.TunnelRunning) return true;
        var route = await routes.ProbeAsync(ct).ConfigureAwait(false);
        return route.Egress == EgressKind.Astrill || route.Targets.Any(t => t.Kind == EgressKind.Astrill);
    }

    public async Task<StepCheck> VerifyAsync(CancellationToken ct)
    {
        var process = await astrill.ProbeAsync(ct).ConfigureAwait(false);
        if (!process.TunnelRunning)
        {
            return StepCheck.Fail("Astrill's tunnel process hasn't started.");
        }

        var adapterInfo = await adapter.ProbeAsync(ct).ConfigureAwait(false);
        if (adapterInfo.Status != AdapterStatus.Up)
        {
            return StepCheck.Fail("The Astrill VPN adapter isn't up yet.");
        }

        var route = await routes.ProbeAsync(ct).ConfigureAwait(false);
        return StepCheck.From(
            route.Egress == EgressKind.Astrill,
            $"Traffic still leaves through {ModeText.Name(route.Egress)}.");
    }

    private async Task<bool> WaitForTunnelAsync(TimeSpan window, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + window;
        while (DateTimeOffset.UtcNow < until)
        {
            if ((await astrill.ProbeAsync(ct).ConfigureAwait(false)).TunnelRunning)
            {
                return true;
            }

            await Task.Delay(timings.PollInterval, ct).ConfigureAwait(false);
        }

        return false;
    }
}

/// <summary>
/// Disconnects Astrill with one toggle press, and restarts Astrill's helper service if the tunnel
/// outlives the press or the app is gone.
/// </summary>
public sealed class AstrillDisconnectStep(
    IAstrillController astrill,
    IRouteProbe routes,
    SwitchTimings timings,
    ILogger? logger = null) : ISwitchStep
{
    public string Title => "Disconnect Astrill";

    public TimeSpan Timeout => timings.Seconds(20);

    public StepSeverity Severity => StepSeverity.Hard;

    public async Task<bool> IsSatisfiedAsync(CancellationToken ct) =>
        (await VerifyAsync(ct).ConfigureAwait(false)).Ok;

    public async Task ApplyAsync(CancellationToken ct)
    {
        var process = await astrill.ProbeAsync(ct).ConfigureAwait(false);
        if (process.TunnelRunning && process.AppRunning)
        {
            logger?.LogDebug("{Event} disconnect attempt {Attempt}", TraceKind.HotkeyAttempt, 1);
            await astrill.PressToggleAsync(ct).ConfigureAwait(false);
            if (await WaitForTunnelGoneAsync(timings.Seconds(12), ct).ConfigureAwait(false))
            {
                return;
            }
        }

        logger?.LogWarning("{Event} Astrill helper restart. App running={AppRunning}, tunnel running={TunnelRunning}",
            TraceKind.Recovery, process.AppRunning, process.TunnelRunning);
        await astrill.RestartHelperServiceAsync(ct).ConfigureAwait(false);
    }

    public async Task<StepCheck> VerifyAsync(CancellationToken ct)
    {
        var process = await astrill.ProbeAsync(ct).ConfigureAwait(false);
        if (process.TunnelRunning)
        {
            return StepCheck.Fail("Astrill's tunnel process is still running.");
        }

        var route = await routes.ProbeAsync(ct).ConfigureAwait(false);
        return StepCheck.From(route.Egress != EgressKind.Astrill && route.Targets.All(t => t.Kind != EgressKind.Astrill),
            "Astrill's routes are still in place.");
    }

    private async Task<bool> WaitForTunnelGoneAsync(TimeSpan window, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + window;
        while (DateTimeOffset.UtcNow < until)
        {
            if (!(await astrill.ProbeAsync(ct).ConfigureAwait(false)).TunnelRunning)
            {
                return true;
            }

            await Task.Delay(timings.PollInterval, ct).ConfigureAwait(false);
        }

        return false;
    }
}
