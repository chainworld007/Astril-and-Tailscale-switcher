using System.Text.Json;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;

namespace TunnelSwitch.App.Hosting;

public static class Diagnostics
{
    // Only include enumerated state and counts. Free-form messages and logs can contain peer names and IPs.
    public static string Serialize(AppSnapshot current, ActivityTimeline? timeline = null)
    {
        var system = current.System;
        return JsonSerializer.Serialize(new
        {
            version = typeof(Diagnostics).Assembly.GetName().Version?.ToString(),
            windows = Environment.OSVersion.Version.ToString(),
            captured = system?.At,
            timeline = timeline?.Snapshot(),
            current.Desired,
            effective = current.Effective?.Mode,
            state = current.State.GetType().Name,
            drift = current.Drift?.Kind,
            failedProbes = system?.ProbeErrors.Count,
            astrill = new
            {
                system?.Astrill.Installed,
                system?.Astrill.AppRunning,
                system?.Astrill.Protocol,
                system?.Astrill.Phase,
                system?.Astrill.Adapter,
                system?.Astrill.AdapterCount,
            },
            tailscale = new
            {
                system?.Tailscale.Installed,
                system?.Tailscale.Service,
                system?.Tailscale.StartType,
                system?.Tailscale.StartupShortcutPresent,
                system?.Tailscale.TrayAppRunning,
                system?.Tailscale.Backend,
                exitNodeOnline = system?.Tailscale.ExitNode?.Online,
                exitNodeOptions = system?.Tailscale.Status?.ExitNodeOptions.Count(),
            },
            route = new
            {
                system?.Route.Egress,
                system?.Route.HasPhysicalDefaultRoute,
                targets = system?.Route.Targets.Select(t => t.Kind),
                publicIpAvailable = system?.PublicIp != null,
            },
        }, JsonFiles.Options);
    }
}
