using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;

namespace TunnelSwitch.App.Presentation;

public sealed record GalleryState(string Name, AppSnapshot Snapshot, AppSettings Settings);

/// <summary>Design-time states for the gallery and the presenter tests. No probes, no system access.</summary>
public static class GalleryStates
{
    public static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 30, 0, TimeSpan.Zero);

    private static readonly AppSettings Settings = new()
    {
        Tailscale = new TailscaleSettings { ExitNode = new ExitNodeSetting { Id = "nHomePc1CNTRL", Name = "home-pc", Ip = "100.101.102.103" } },
    };

    private static readonly PublicIpInfo JapanIp = new("203.0.113.24", "JP", "Japan", Now, "Cloudflare");
    private static readonly PublicIpInfo HomeIp = new("198.51.100.7", "US", "United States", Now, "Cloudflare");
    private static readonly PublicIpInfo RealIp = new("192.0.2.45", "CN", "China", Now, "Cloudflare");

    public static IReadOnlyList<GalleryState> All { get; } =
    [
        Make("astrill-on", VpnMode.Astrill, new IdleState(VpnMode.Astrill, true), AstrillSystem(JapanIp)),
        Make("tailscale-on", VpnMode.Tailscale, new IdleState(VpnMode.Tailscale, true), TailscaleSystem(HomeIp, online: true), since: Now.AddMinutes(-3).AddSeconds(-10)),
        Make("direct", VpnMode.Direct, new IdleState(VpnMode.Direct, true), DirectSystem(RealIp)),
        Make("switching", VpnMode.Astrill, Switching(), AstrillSystem(JapanIp) with { Astrill = AstrillSystem(JapanIp).Astrill with { Phase = TunnelPhase.Disconnecting } }),
        Make("not-verified", VpnMode.Astrill, new IdleState(VpnMode.Astrill, false), AstrillSystem(null)),
        Make("returned", VpnMode.Astrill,
            new FailedState(VpnMode.Tailscale, "Connect to exit node", "Exit node home-pc is offline", VpnMode.Astrill, false), AstrillSystem(JapanIp)),
        Make("drift-astrill-dropped", VpnMode.Astrill, new IdleState(VpnMode.Astrill, true), DirectSystem(RealIp),
            drift: new DriftIssue(DriftKind.AstrillDropped, "Astrill dropped", "Your traffic is direct.", DriftAction.Reconnect)),
        Make("exit-node-offline", VpnMode.Tailscale, new IdleState(VpnMode.Tailscale, true), TailscaleSystem(HomeIp, online: false),
            drift: new DriftIssue(DriftKind.ExitNodeOffline, "Exit node offline", "Your exit node stopped answering.",
                DriftAction.BackToAstrill, DriftAction.PickExitNode)),
        Make("waiting-for-network", VpnMode.Astrill, new WaitingForNetworkState(VpnMode.Astrill), OfflineSystem()),
        Make("no-network", VpnMode.Astrill, new IdleState(VpnMode.Astrill, true), OfflineSystem(),
            drift: new DriftIssue(DriftKind.NoNetwork, "No network connection", "Reconnect Wi-Fi or Ethernet to check VPN status.", null)),
        Make("startup-countdown", VpnMode.Astrill, new CountdownState(VpnMode.Astrill, 4), DirectSystem(RealIp)),
        Make("tailscale-not-installed", VpnMode.Astrill, new IdleState(VpnMode.Astrill, true),
            AstrillSystem(JapanIp) with { Tailscale = TailscaleState.Absent }, settings: new AppSettings()),
    ];

    private static GalleryState Make(
        string name, VpnMode desired, AppState state, SystemSnapshot system,
        DriftIssue? drift = null, DateTimeOffset? since = null, AppSettings? settings = null) =>
        new(name, new AppSnapshot(state, desired, since ?? Now.AddHours(-1).AddMinutes(-12).AddSeconds(-45), system,
            ModeClassifier.Classify(system), drift), settings ?? Settings);

    private static SwitchingState Switching() => new(
        VpnMode.Tailscale, VpnMode.Astrill,
        [
            new StageProgress("Turn off Astrill", StageStatus.Done, TimeSpan.FromSeconds(3.4), null, Now.AddSeconds(-9)),
            new StageProgress("Start Tailscale", StageStatus.Running, null, "Start Tailscale service", Now.AddSeconds(-5.6)),
            new StageProgress("Connect to exit node", StageStatus.Pending, null, null, null),
            new StageProgress("Verify", StageStatus.Pending, null, null, null),
        ],
        Now.AddSeconds(-9), true, false);

    private static SystemSnapshot AstrillSystem(PublicIpInfo? ip) => new(
        Now,
        new TailscaleState(true, ServiceRunState.Stopped, ServiceStartType.Disabled, false, false, null),
        new AstrillState(true, true, AstrillProtocol.WireGuard, TunnelPhase.Connected, AdapterStatus.Up,
            Guid.Parse("a6faee36-3f6e-4b2a-9e08-750de4de0f26"), 1, Now.AddHours(-1).AddMinutes(-12).AddSeconds(-45)),
        new RouteState(EgressKind.Astrill, true, "Astrill VPN", []),
        ip,
        []);

    private static SystemSnapshot TailscaleSystem(PublicIpInfo ip, bool online) => new(
        Now,
        new TailscaleState(true, ServiceRunState.Running, ServiceStartType.Manual, false, true,
            new TailscaleStatus(TailscaleBackend.Running, null, [],
                new ExitNodeStatus("nHomePc1CNTRL", online, ["100.101.102.103"]), [])),
        new AstrillState(true, false, AstrillProtocol.Unknown, TunnelPhase.Disconnected, AdapterStatus.Missing, null, 0, null),
        new RouteState(EgressKind.Tailscale, true, "Tailscale", []),
        ip,
        []);

    private static SystemSnapshot DirectSystem(PublicIpInfo ip) => new(
        Now,
        new TailscaleState(true, ServiceRunState.Stopped, ServiceStartType.Disabled, false, false, null),
        new AstrillState(true, true, AstrillProtocol.Unknown, TunnelPhase.Disconnected, AdapterStatus.Down,
            Guid.Parse("a6faee36-3f6e-4b2a-9e08-750de4de0f26"), 1, null),
        new RouteState(EgressKind.Physical, true, "Wi-Fi", []),
        ip,
        []);

    private static SystemSnapshot OfflineSystem() => new(
        Now,
        new TailscaleState(true, ServiceRunState.Stopped, ServiceStartType.Disabled, false, false, null),
        new AstrillState(true, true, AstrillProtocol.Unknown, TunnelPhase.Disconnected, AdapterStatus.Down, null, 1, null),
        RouteState.Offline,
        null,
        []);
}
