using System.Globalization;
using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.App.Presentation;

/// <summary>Turns an <see cref="AppSnapshot"/> into the words and states the window shows (section 7 copy table).</summary>
public static class StatusPresenter
{
    public static HomeView Present(AppSnapshot snapshot, AppSettings settings, DateTimeOffset now)
    {
        var system = snapshot.System;
        var exitNode = ActiveExitNodeName(system, settings);
        var status = PresentStatus(snapshot, settings, now);
        var astrill = PresentTile(VpnMode.Astrill, snapshot, settings);
        var tailscale = PresentTile(VpnMode.Tailscale, snapshot, settings);
        var activity = snapshot.State is SwitchingState switching
            ? StageRows(switching, now)
            : HealthRows(ObservedMode(snapshot) ?? snapshot.Desired, system, exitNode);

        return new HomeView(status, astrill, tailscale, activity, PresentFooter(snapshot), PresentTray(snapshot));
    }

    public static string FormatUptime(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}");
    }

    public static string FormatSeconds(TimeSpan span) =>
        span.TotalSeconds < 10
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, span.TotalSeconds):0.0} s")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0} s");

    private static StatusView PresentStatus(AppSnapshot snapshot, AppSettings settings, DateTimeOffset now)
    {
        var system = snapshot.System;
        var ip = system?.PublicIp;
        var address = ip?.Address;
        var country = ip?.Country ?? ip?.CountryCode;
        var exitNode = ActiveExitNodeName(system, settings);

        switch (snapshot.State)
        {
            case AwaitingModeChoiceState:
                return new StatusView("Choose a connection", StatusTone.Warning, null, null, null, false,
                    "The initial connection was unclear. Choose a VPN or turn both off to continue.");

            case SwitchingState switching:
            {
                var current = switching.CurrentStage >= 0 ? switching.Stages[switching.CurrentStage].Title : "Finishing";
                var verb = switching.IsRollback ? "Returning to" : "Switching to";
                return new StatusView($"{verb} {ModeText.Name(switching.Target)}…", Tone(switching.Target), address, country, null, false,
                    $"{current} · {FormatSeconds(now - switching.StartedAt)}");
            }

            case CountdownState countdown:
                return new StatusView($"Restoring {ModeText.Name(countdown.Target)} in {countdown.SecondsLeft} s", Tone(countdown.Target),
                    address, country, null, false, "On a hotel or airport network? Stay direct to sign in first.",
                    "Stay Direct", UiAction.StayDirect);

            case WaitingForNetworkState waiting:
                return new StatusView("Waiting for network…", StatusTone.Neutral, null, null, null, false,
                    $"Will restore {ModeText.Name(waiting.Desired)} once online.", "Stay Direct", UiAction.StayDirect);

            case FailedState failed:
                return PresentFailure(failed, system, address, country);
        }

        var drift = snapshot.Drift;
        // The watchdog can be disabled or in its grace period. Never verify a different device.
        if (drift == null && snapshot.Desired == VpnMode.Tailscale && ObservedMode(snapshot) == VpnMode.Tailscale
            && system?.Tailscale.Status is { } active && settings.Tailscale.ExitNode.IsConfigured
            && !ExitNodeResolver.IsActive(active, settings.Tailscale.ExitNode))
            drift = DriftIssue.ExitNodeChanged;
        if (drift != null)
        {
            return drift.Kind == DriftKind.NoNetwork
                ? new StatusView(drift.Title, StatusTone.Warning, null, null, null, false, drift.Message)
                : new StatusView(drift.Title, StatusTone.Warning, address, country, null, false, drift.Message,
                    ActionLabel(drift.PrimaryAction), ToUiAction(drift.PrimaryAction), snapshot.Desired,
                    drift.SecondaryAction is { } secondary ? ActionLabel(secondary) : null,
                    drift.SecondaryAction is { } s ? ToUiAction(s) : UiAction.None);
        }

        if (system == null)
            return new StatusView("Checking VPN status…", StatusTone.Neutral, null, null, null, false, "Reading Windows routes and services.");
        if (snapshot.Effective is { Mode: EffectiveMode.Mixed or EffectiveMode.Unknown } uncertain)
            return new StatusView("Check your connection", StatusTone.Warning, null, null, null, false, uncertain.Reason,
                "Repair", UiAction.Repair, snapshot.Desired);
        if (system.Route.Egress == EgressKind.None)
            return new StatusView("No network connection", StatusTone.Warning, null, null, null, false,
                "Reconnect Wi-Fi or Ethernet to check VPN status.");
        if (system.Tailscale.ExitNode is { Online: false })
            return new StatusView("Exit node offline", StatusTone.Warning, null, null, null, false,
                "Your exit node stopped answering.", "Pick another", UiAction.PickExitNode);

        var observed = ObservedMode(snapshot);
        if (observed != snapshot.Desired)
        {
            var headline = observed switch
            {
                VpnMode.Direct => "Your traffic is direct",
                null => "Checking VPN status…",
                _ => $"Traffic uses {observed}",
            };
            return new StatusView(headline,
                StatusTone.Warning, null, null, null, false, $"You selected {snapshot.Desired}.",
                "Reconnect", UiAction.Repair, snapshot.Desired);
        }

        var verified = ip != null;
        if (!verified && !settings.Switching.VerifyPublicIp && observed != VpnMode.Direct)
            return new StatusView($"Connected to {observed}", Tone(snapshot.Desired), null, null, null, false,
                "Public IP checks are off.");
        var since = snapshot.ModeSince;
        switch (snapshot.Desired)
        {
            case VpnMode.Astrill:
            {
                var protocol = system?.Astrill.Protocol is { } p and not AstrillProtocol.Unknown ? ModeText.Name(p) : "Astrill";
                var connectedSince = system?.Astrill.ConnectedSince ?? since;
                return verified
                    ? new StatusView("IPv4 routes use Astrill", StatusTone.Astrill, address, country, "Verified", true,
                        connectedSince is { } c ? $"{protocol} · connected {FormatUptime(now - c)}" : protocol)
                    : new StatusView("Connected to Astrill (not verified)", StatusTone.Astrill, address, country, "Not verified", false,
                        "Traffic is routed through Astrill, but public IP check failed.");
            }

            case VpnMode.Tailscale:
                return verified
                    ? new StatusView("IPv4 routes use Tailscale", StatusTone.Tailscale, address, country, "Verified", true,
                        since is { } t ? $"Exit node {exitNode} · connected {FormatUptime(now - t)}" : $"Exit node {exitNode}")
                    : new StatusView("Connected to Tailscale (not verified)", StatusTone.Tailscale, address, country, "Not verified", false,
                        "Traffic is routed through Tailscale, but public IP check failed.");

            default:
                return new StatusView("No VPN. Traffic is direct", StatusTone.Direct, address, country, null, false, "Your real IP");
        }
    }

    private static StatusView PresentFailure(FailedState failed, SystemSnapshot? system, string? address, string? country)
    {
        var target = ModeText.Name(failed.Target);
        var reason = failed.Reason.TrimEnd('.') + ".";
        var observed = system == null ? null : ModeClassifier.ConfirmedMode(system);
        var message = failed switch
        {
            _ when system != null && observed == null => $"Current connection unknown. {reason}",
            _ when observed == VpnMode.Direct && failed.ReturnedTo != VpnMode.Direct => $"Traffic is direct. {reason}",
            _ when observed is { } active && active != failed.ReturnedTo => $"Traffic uses {ModeText.Name(active)}. {reason}",
            { ReturnedTo: VpnMode.Direct, ReturnFailed: true } => $"{reason} Couldn't go back either, so traffic is direct.",
            { ReturnedTo: { } back } when back != failed.Target => $"{reason} Went back to {ModeText.Name(back)}.",
            _ => reason,
        };

        var tone = failed.ReturnedTo is null || failed.ReturnFailed ? StatusTone.Error : StatusTone.Warning;
        return new StatusView($"Couldn't switch to {target}", tone, address, country, null, false, message,
            "Retry", UiAction.Retry, failed.Target);
    }

    private static TileView PresentTile(VpnMode mode, AppSnapshot snapshot, AppSettings settings)
    {
        var system = snapshot.System;
        var title = ModeText.Name(mode);
        var hint = mode == VpnMode.Astrill ? "Ctrl+1" : "Ctrl+2";
        var installed = mode == VpnMode.Astrill
            ? system?.Astrill.Installed ?? true
            : system?.Tailscale.Installed ?? true;

        var subtitle = mode == VpnMode.Astrill
            ? system?.Astrill.Protocol is { } p and not AstrillProtocol.Unknown ? ModeText.Name(p) : "StealthVPN or WireGuard"
            : settings.Tailscale.ExitNode.IsConfigured ? $"via {ExitNodeName(settings)} ▾" : "Pick an exit node ▾";

        TileState state;
        var blocked = false;
        if (!installed)
        {
            state = TileState.NotInstalled;
            subtitle = "Not installed";
        }
        else if (snapshot.State is SwitchingState switching)
        {
            state = switching.Target == mode ? TileState.Switching : TileState.Off;
            blocked = switching.Target != mode;
        }
        else if (snapshot.State is FailedState failed && failed.Target == mode && snapshot.Desired != mode)
        {
            state = TileState.Failed;
        }
        else
        {
            state = ObservedMode(snapshot) == mode ? TileState.On : TileState.Off;
        }

        var pill = state switch
        {
            TileState.On => "On",
            TileState.Switching => "Connecting…",
            TileState.Failed => "Failed",
            TileState.NotInstalled => "Not installed",
            _ => "Off",
        };

        return new TileView(mode, title, subtitle, hint, state, blocked, pill, $"{title}, {pill.TrimEnd('…').ToLowerInvariant()}");
    }

    private static FooterView PresentFooter(AppSnapshot snapshot) => snapshot.State switch
    {
        SwitchingState switching => new FooterView("Cancel", UiAction.Cancel, switching.CanCancel),
        CountdownState or WaitingForNetworkState => new FooterView("Stay Direct", UiAction.StayDirect, true),
        _ => new FooterView("Turn both off", UiAction.SwitchDirect,
            snapshot.State is AwaitingModeChoiceState || snapshot.Desired != VpnMode.Direct || snapshot.Effective?.Mode is not (null or EffectiveMode.Direct)
                || snapshot.System?.Tailscale.ServiceActive == true),
    };

    private static VpnMode? ObservedMode(AppSnapshot snapshot) => snapshot.Effective?.Mode switch
    {
        EffectiveMode.Astrill when snapshot.System?.Astrill.Phase == TunnelPhase.Connected => VpnMode.Astrill,
        EffectiveMode.Tailscale when snapshot.System?.Tailscale.ExitNode?.Online == true => VpnMode.Tailscale,
        EffectiveMode.Direct => VpnMode.Direct,
        _ => null,
    };

    private static TrayView PresentTray(AppSnapshot snapshot)
    {
        var observed = ObservedMode(snapshot);
        var glyph = ToGlyph(observed ?? VpnMode.Direct);
        var ip = snapshot.System?.PublicIp?.Address;
        var attention = snapshot.State is FailedState || snapshot.Drift is { Kind: not DriftKind.NoNetwork };
        if (snapshot.State is SwitchingState switching)
        {
            return new TrayView(glyph, ToGlyph(switching.Target), false, $"Tunnel Switch: switching to {ModeText.Name(switching.Target)}");
        }

        var label = snapshot.System?.Route.Egress == EgressKind.None ? "Offline" : observed?.ToString() ?? "Checking connection";
        var tooltip = ip is null || observed == null
            ? $"Tunnel Switch: {label}"
            : $"Tunnel Switch: {label} · {ip}";
        return new TrayView(glyph, null, attention, tooltip);
    }

    private static IReadOnlyList<ActivityRow> StageRows(SwitchingState switching, DateTimeOffset now) =>
        switching.Stages.Select(stage => stage.Status switch
        {
            StageStatus.Running => new ActivityRow(ActivityIcon.Running, stage.Title,
                stage.StartedAt is { } started ? FormatSeconds(now - started) : ""),
            StageStatus.Done => new ActivityRow(ActivityIcon.Ok, stage.Title, stage.Duration is { } d ? FormatSeconds(d) : ""),
            StageStatus.Failed => new ActivityRow(ActivityIcon.Fail, stage.Title, stage.Duration is { } f ? FormatSeconds(f) : ""),
            StageStatus.Cancelled => new ActivityRow(ActivityIcon.Cancelled, stage.Title, "cancelled"),
            _ => new ActivityRow(ActivityIcon.Pending, stage.Title, ""),
        }).ToArray();

    private static IReadOnlyList<ActivityRow> HealthRows(VpnMode desired, SystemSnapshot? system, string exitNode)
    {
        if (system is null)
        {
            return
            [
                new ActivityRow(ActivityIcon.Pending, "Tunnel", "checking…"),
                new ActivityRow(ActivityIcon.Pending, "Adapter", "checking…"),
                new ActivityRow(ActivityIcon.Pending, "Route", "checking…"),
                new ActivityRow(ActivityIcon.Pending, "Tailscale service", "checking…"),
            ];
        }

        var astrill = system.Astrill;
        var tailscale = system.Tailscale;
        var route = system.Route;

        var tailscaleService = !tailscale.Installed
            ? new ActivityRow(ActivityIcon.Ok, "Tailscale service", "not installed")
            : tailscale.ServiceActive
                ? new ActivityRow(desired == VpnMode.Tailscale ? ActivityIcon.Ok : ActivityIcon.Fail, "Tailscale service", "running")
                : new ActivityRow(desired == VpnMode.Tailscale ? ActivityIcon.Fail : ActivityIcon.Ok, "Tailscale service", "stopped");

        var astrillTunnel = astrill.Phase switch
        {
            TunnelPhase.Connected => new ActivityRow(desired == VpnMode.Astrill ? ActivityIcon.Ok : ActivityIcon.Fail, "Tunnel",
                $"{ModeText.Name(astrill.Protocol)} running"),
            TunnelPhase.Connecting => new ActivityRow(ActivityIcon.Running, "Tunnel", "connecting"),
            TunnelPhase.Disconnecting => new ActivityRow(ActivityIcon.Running, "Tunnel", "disconnecting"),
            _ => new ActivityRow(desired == VpnMode.Astrill ? ActivityIcon.Fail : ActivityIcon.Ok, "Astrill",
                desired == VpnMode.Astrill ? "not connected" : "disconnected"),
        };

        var routeRow = route.Egress switch
        {
            EgressKind.Split => new ActivityRow(ActivityIcon.Fail, "Route", "split across interfaces"),
            EgressKind.None => new ActivityRow(ActivityIcon.Warn, "Route", "no route"),
            var egress when egress == Expected(desired) => new ActivityRow(ActivityIcon.Ok, "Route",
                egress == EgressKind.Physical ? $"direct via {route.InterfaceName}" : $"IPv4 through {ModeText.Name(egress)}"),
            var egress => new ActivityRow(ActivityIcon.Fail, "Route", $"through {ModeText.Name(egress)}"),
        };

        switch (desired)
        {
            case VpnMode.Astrill:
                var adapter = astrill.Adapter switch
                {
                    AdapterStatus.Up => new ActivityRow(ActivityIcon.Ok, "Adapter", "Astrill VPN up"),
                    AdapterStatus.Down => new ActivityRow(ActivityIcon.Warn, "Adapter", "Astrill VPN down"),
                    _ => new ActivityRow(ActivityIcon.Fail, "Adapter", "Astrill VPN missing"),
                };
                return [astrillTunnel, adapter, routeRow, tailscaleService];

            case VpnMode.Tailscale:
                var exit = tailscale.ExitNode switch
                {
                    { Online: true } => new ActivityRow(ActivityIcon.Ok, "Exit node", $"{exitNode} online"),
                    { Online: false } => new ActivityRow(ActivityIcon.Fail, "Exit node", $"{exitNode} offline"),
                    _ => new ActivityRow(ActivityIcon.Fail, "Exit node", "not in use"),
                };
                return [tailscaleService, exit, routeRow, astrillTunnel];

            default:
                var network = route.HasPhysicalDefaultRoute
                    ? new ActivityRow(ActivityIcon.Ok, "Network", "online")
                    : new ActivityRow(ActivityIcon.Warn, "Network", "offline");
                return [astrillTunnel, tailscaleService, routeRow, network];
        }
    }

    private static EgressKind Expected(VpnMode mode) => mode switch
    {
        VpnMode.Astrill => EgressKind.Astrill,
        VpnMode.Tailscale => EgressKind.Tailscale,
        _ => EgressKind.Physical,
    };

    private static StatusTone Tone(VpnMode mode) => mode switch
    {
        VpnMode.Astrill => StatusTone.Astrill,
        VpnMode.Tailscale => StatusTone.Tailscale,
        _ => StatusTone.Direct,
    };

    private static TrayGlyph ToGlyph(VpnMode mode) => mode switch
    {
        VpnMode.Astrill => TrayGlyph.Astrill,
        VpnMode.Tailscale => TrayGlyph.Tailscale,
        _ => TrayGlyph.Direct,
    };

    private static string ActiveExitNodeName(SystemSnapshot? system, AppSettings settings)
    {
        var status = system?.Tailscale.Status;
        if (status?.ActiveExitNodePeer is { } peer) return peer.DisplayName;
        if (status?.ExitNode != null && !ExitNodeResolver.IsActive(status, settings.Tailscale.ExitNode))
            return "another device";
        return ExitNodeName(settings);
    }

    private static string ExitNodeName(AppSettings settings)
    {
        var exitNode = settings.Tailscale.ExitNode;
        return exitNode.Name.Length > 0 ? exitNode.Name : exitNode.Id.Length > 0 ? exitNode.Id : "exit node";
    }

    private static string? ActionLabel(DriftAction? action) => action switch
    {
        DriftAction.Repair => "Repair",
        DriftAction.Reconnect => "Reconnect",
        DriftAction.BackToAstrill => "Back to Astrill",
        DriftAction.PickExitNode => "Pick another",
        DriftAction.Fix => "Fix",
        _ => null,
    };

    private static UiAction ToUiAction(DriftAction? action) => action switch
    {
        DriftAction.Repair or DriftAction.Reconnect or DriftAction.Fix => UiAction.Repair,
        DriftAction.BackToAstrill => UiAction.BackToAstrill,
        DriftAction.PickExitNode => UiAction.PickExitNode,
        _ => UiAction.None,
    };
}
