using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.Core.Monitoring;

/// <summary>
/// Compares what the user chose with what the probes see. It stays quiet for a grace period
/// after resume or a network change, and reports "No network" rather than drift while offline.
/// </summary>
public sealed class Watchdog(TimeProvider time)
{
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AstrillDropDelay = TimeSpan.FromSeconds(30);

    private DateTimeOffset _quietUntil = DateTimeOffset.MinValue;
    private DateTimeOffset? _astrillDownSince;

    public void NotifyDisturbance() => _quietUntil = time.GetUtcNow() + Grace;

    public void Reset()
    {
        _astrillDownSince = null;
        NotifyDisturbance();
    }

    public DriftIssue? Evaluate(VpnMode desired, SystemSnapshot snapshot, ModeClassification classification) =>
        Evaluate(desired, snapshot, classification, null);

    public DriftIssue? Evaluate(VpnMode desired, SystemSnapshot snapshot, ModeClassification classification, ExitNodeSetting? configured)
    {
        var now = time.GetUtcNow();
        var route = snapshot.Route;
        var tailscale = snapshot.Tailscale;
        var astrill = snapshot.Astrill;

        if (desired == VpnMode.Astrill && astrill.Phase != TunnelPhase.Connected && route.HasPhysicalDefaultRoute)
        {
            _astrillDownSince ??= now;
        }
        else
        {
            _astrillDownSince = null;
        }

        if (!route.HasPhysicalDefaultRoute && route.Egress is EgressKind.None or EgressKind.Physical)
        {
            return new DriftIssue(DriftKind.NoNetwork, "No network connection",
                "Reconnect Wi-Fi or Ethernet to check VPN status.", null);
        }

        if (now < _quietUntil || !snapshot.IsComplete)
        {
            return null;
        }

        if (desired != VpnMode.Tailscale && tailscale.Installed
            && (tailscale.ServiceActive || tailscale.StartType == ServiceStartType.Automatic || tailscale.StartupShortcutPresent))
        {
            return new DriftIssue(DriftKind.TailscaleAutostartReturned, "Tailscale started on its own",
                tailscale.ServiceActive
                    ? "The Tailscale service is running outside Tailscale mode. It removes Astrill's adapter."
                    : "Tailscale is set to start at sign-in again, probably after an update.",
                DriftAction.Repair);
        }

        if (classification.Mode == EffectiveMode.Mixed)
        {
            return new DriftIssue(DriftKind.Mixed, "Check your VPN routes", classification.Reason, DriftAction.Fix);
        }

        if (desired == VpnMode.Astrill && _astrillDownSince is { } since && now - since >= AstrillDropDelay)
        {
            return new DriftIssue(DriftKind.AstrillDropped, "Astrill dropped", "Your traffic is direct.", DriftAction.Reconnect);
        }

        if (desired == VpnMode.Tailscale)
        {
            var exitNode = tailscale.ExitNode;
            if (exitNode is null)
            {
                return new DriftIssue(DriftKind.ExitNodeOffline, "No exit node in use",
                    "Tailscale is connected without an exit node, so your traffic is direct.",
                    DriftAction.BackToAstrill, DriftAction.PickExitNode);
            }

            if (!exitNode.Online)
            {
                return new DriftIssue(DriftKind.ExitNodeOffline, "Exit node offline",
                    "Your exit node stopped answering.", DriftAction.BackToAstrill, DriftAction.PickExitNode);
            }

            if (configured is { IsConfigured: true } && tailscale.Status is { } status && !ExitNodeResolver.IsActive(status, configured))
            {
                return DriftIssue.ExitNodeChanged;
            }
        }

        return null;
    }
}
