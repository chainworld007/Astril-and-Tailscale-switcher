using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.Classification;

public sealed record ModeClassification(EffectiveMode Mode, string Reason);

public static class ModeClassifier
{
    // Classification also describes transitions. Only a settled connection can be adopted or reported as active.
    public static VpnMode? ConfirmedMode(SystemSnapshot snapshot) => Classify(snapshot).Mode switch
    {
        EffectiveMode.Astrill when snapshot.Astrill.Phase == TunnelPhase.Connected => VpnMode.Astrill,
        EffectiveMode.Tailscale when snapshot.Tailscale.ExitNode?.Online == true => VpnMode.Tailscale,
        EffectiveMode.Direct when snapshot.Astrill.Phase == TunnelPhase.Disconnected
            && snapshot.Route.Egress == EgressKind.Physical => VpnMode.Direct,
        _ => null,
    };

    public static ModeClassification Classify(SystemSnapshot snapshot)
    {
        if (!snapshot.IsComplete)
        {
            return new(EffectiveMode.Unknown, $"Couldn't read: {string.Join(", ", snapshot.ProbeErrors)}");
        }

        var egress = snapshot.Route.Egress;
        var astrill = snapshot.Astrill;
        var tailscale = snapshot.Tailscale;

        var astrillOn = astrill.Phase == TunnelPhase.Connected
            || (astrill.Phase is TunnelPhase.Connecting or TunnelPhase.Disconnecting && egress == EgressKind.Astrill);
        var tailscaleService = tailscale.ServiceActive;
        var tailscaleExitNode = tailscaleService
            && tailscale.Backend == TailscaleBackend.Running
            && tailscale.ExitNode is not null;

        if (egress == EgressKind.Split)
        {
            return new(EffectiveMode.Mixed, "IPv4 routes are split or the tunnel doesn't cover both halves of IPv4.");
        }

        if (snapshot.Route.Targets.Any(t => t.Kind != egress))
        {
            return new(EffectiveMode.Mixed, "The route checks disagree or one of the addresses has no route.");
        }

        if (astrillOn && tailscaleService)
        {
            return new(EffectiveMode.Mixed, "Astrill is connected while the Tailscale service is running.");
        }

        if (astrillOn)
        {
            return egress == EgressKind.Astrill
                ? new(EffectiveMode.Astrill, "Astrill tunnel is connected and carries the default routes.")
                : new(EffectiveMode.Mixed, $"Astrill is connected but traffic leaves through {ModeText.Name(egress)}.");
        }

        if (tailscaleExitNode)
        {
            return egress == EgressKind.Tailscale
                ? new(EffectiveMode.Tailscale, "Tailscale exit node is active and carries the default routes.")
                : new(EffectiveMode.Mixed, $"A Tailscale exit node is set but traffic leaves through {ModeText.Name(egress)}.");
        }

        return egress is EgressKind.Physical or EgressKind.None
            ? new(EffectiveMode.Direct, tailscaleService
                ? "Tailscale runs without an exit node; traffic is direct."
                : "Neither tunnel is active; traffic is direct.")
            : new(EffectiveMode.Mixed, $"Traffic leaves through {ModeText.Name(egress)} but neither tunnel reports connected.");
    }
}
