using Microsoft.Extensions.Logging;
using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.Switching;

/// <summary>Stable event names shared by the local log and the diagnostics timeline.</summary>
public enum TraceKind
{
    SessionStarted, SwitchRequested, SwitchFinished, SwitchBusy, CancelRequested,
    Preflight, BeforeSwitch, AfterPlan, PlanStarted, PlanFinished, Recovery,
    StageStarted, StageFinished, StepStarted, CheckFinished, ApplyStarted, ApplyFinished,
    Verification, StepFinished, Retry, ProcessStarted, ProcessFinished, ProbeChanged,
    NetworkChanged, Suspended, Resumed, DriftChanged, PublicIpCheck, RouteChecked,
    ExitNodeChecked, HotkeyAttempt, Startup, SettingsChanged, Shutdown,
    StepError, ProbeFailed, SlowProbe, UnhandledError,
    InstallCheck, InstallRepair,
}

internal enum PlanPurpose { Forward, Rollback, DirectFallback }

public static class SwitchTrace
{
    // Log observations already made by the engine. Extra probes could change switch timings.
    public static void LogSnapshot(this ILogger logger, TraceKind kind, SystemSnapshot s, double elapsedMs)
    {
        var a = s.Astrill;
        var t = s.Tailscale;
        logger.LogDebug(
            "{Event} in {ElapsedMs:0.0} ms. Effective={Effective}, physical default={PhysicalDefault}, egress={Egress}, " +
            "Astrill installed={AstrillInstalled}, app={AppRunning}, protocol={Protocol}, phase={TunnelPhase}, adapter={Adapter}, count={AdapterCount}, " +
            "Tailscale installed={TailscaleInstalled}, service={Service}, start={StartType}, shortcut={Shortcut}, tray={Tray}, backend={Backend}, " +
            "exit selected={ExitSelected}, online={ExitOnline}, options={ExitOptions}, health issues={HealthCount}, " +
            "public IP available={HasPublicIp}, probe errors={ErrorCount} {ProbeErrors}",
            kind, elapsedMs, ModeClassifier.Classify(s).Mode, s.Route.HasPhysicalDefaultRoute, s.Route.Egress,
            a.Installed, a.AppRunning, a.Protocol, a.Phase, a.Adapter, a.AdapterCount,
            t.Installed, t.Service, t.StartType, t.StartupShortcutPresent, t.TrayAppRunning, t.Backend,
            t.ExitNode != null, t.ExitNode?.Online, t.Status?.ExitNodeOptions.Count(), t.Status?.Health.Count,
            s.PublicIp != null, s.ProbeErrors.Count, string.Join(", ", s.ProbeErrors));
        logger.LogRoutes(s.Route);
    }

    public static void LogRoutes(this ILogger logger, RouteState route)
    {
        for (var i = 0; i < route.Targets.Count; i++)
        {
            var target = route.Targets[i];
            logger.LogDebug("{Event} #{RouteIndex} {Address} via {Egress} ({Interface})",
                TraceKind.RouteChecked, i + 1, target.Address, target.Kind, target.InterfaceName);
        }
    }
}
