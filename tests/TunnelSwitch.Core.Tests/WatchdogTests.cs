using Microsoft.Extensions.Time.Testing;
using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Monitoring;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class WatchdogTests
{
    private readonly FakeTimeProvider _time = new();

    private DriftIssue? Evaluate(Watchdog watchdog, VpnMode desired, SystemSnapshot snapshot) =>
        watchdog.Evaluate(desired, snapshot, ModeClassifier.Classify(snapshot));

    [Fact]
    public void Healthy_astrill_mode_has_no_drift()
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make(astrill: TunnelPhase.Connected, egress: EgressKind.Astrill));

        Assert.Null(drift);
    }

    [Fact]
    public void Offline_reports_no_network_instead_of_drift()
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make(egress: EgressKind.None, physicalRoute: false));

        Assert.Equal(DriftKind.NoNetwork, drift?.Kind);
        Assert.Null(drift?.PrimaryAction);
    }

    [Theory]
    [InlineData(ServiceRunState.Running, ServiceStartType.Disabled, false)]
    [InlineData(ServiceRunState.Stopped, ServiceStartType.Automatic, false)]
    [InlineData(ServiceRunState.Stopped, ServiceStartType.Disabled, true)]
    public void Tailscale_autostart_returning_outside_tailscale_mode_offers_repair(
        ServiceRunState service, ServiceStartType startType, bool shortcut)
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Direct,
            Snapshots.Make(service: service, startType: startType, shortcut: shortcut));

        Assert.Equal(DriftKind.TailscaleAutostartReturned, drift?.Kind);
        Assert.Equal(DriftAction.Repair, drift?.PrimaryAction);
    }

    [Fact]
    public void Mixed_routes_offer_fix()
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make(egress: EgressKind.Split));

        Assert.Equal(new DriftIssue(DriftKind.Mixed, "Check your VPN routes",
            "IPv4 routes are split or the tunnel doesn't cover both halves of IPv4.", DriftAction.Fix),
            drift);
    }

    [Fact]
    public void Astrill_dropped_is_reported_only_after_thirty_seconds_down()
    {
        var watchdog = new Watchdog(_time);
        var down = Snapshots.Make();

        Assert.Null(Evaluate(watchdog, VpnMode.Astrill, down));
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Null(Evaluate(watchdog, VpnMode.Astrill, down));
        _time.Advance(TimeSpan.FromSeconds(1));

        var drift = Evaluate(watchdog, VpnMode.Astrill, down);

        Assert.Equal(new DriftIssue(DriftKind.AstrillDropped, "Astrill dropped", "Your traffic is direct.", DriftAction.Reconnect), drift);
    }

    [Fact]
    public void Astrill_coming_back_resets_the_drop_timer()
    {
        var watchdog = new Watchdog(_time);
        Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make());
        _time.Advance(TimeSpan.FromSeconds(20));
        Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make(astrill: TunnelPhase.Connected, egress: EgressKind.Astrill));
        _time.Advance(TimeSpan.FromSeconds(20));

        Assert.Null(Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make()));
    }

    [Fact]
    public void Exit_node_set_while_traffic_leaves_directly_is_reported_as_mixed()
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Tailscale, Snapshots.Make(
            service: ServiceRunState.Running, startType: ServiceStartType.Manual, exitNode: true, exitNodeOnline: false,
            egress: EgressKind.Physical));

        Assert.Equal(DriftKind.Mixed, drift?.Kind);
    }

    [Fact]
    public void Mesh_only_tailscale_in_tailscale_mode_reports_no_exit_node()
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Tailscale, Snapshots.Make(
            service: ServiceRunState.Running, startType: ServiceStartType.Manual, exitNode: false));

        Assert.Equal(DriftKind.ExitNodeOffline, drift?.Kind);
        Assert.Equal(DriftAction.BackToAstrill, drift?.PrimaryAction);
        Assert.Equal(DriftAction.PickExitNode, drift?.SecondaryAction);
    }

    [Fact]
    public void Exit_node_reported_offline_while_routes_still_point_at_tailscale_offers_back_to_astrill()
    {
        var watchdog = new Watchdog(_time);

        var drift = Evaluate(watchdog, VpnMode.Tailscale, Snapshots.Make(
            service: ServiceRunState.Running, startType: ServiceStartType.Manual, exitNode: true, exitNodeOnline: false,
            egress: EgressKind.Tailscale));

        Assert.Equal(new DriftIssue(DriftKind.ExitNodeOffline, "Exit node offline", "Your exit node stopped answering.",
            DriftAction.BackToAstrill, DriftAction.PickExitNode), drift);
    }

    [Fact]
    public void Changed_online_exit_node_offers_reconnection_and_clears_when_restored()
    {
        var watchdog = new Watchdog(_time);
        var snapshot = Snapshots.Make(service: ServiceRunState.Running, exitNode: true, egress: EgressKind.Tailscale);
        var classification = ModeClassifier.Classify(snapshot);
        var other = new ExitNodeSetting { Id = "another" };

        var drift = watchdog.Evaluate(VpnMode.Tailscale, snapshot, classification, other);

        Assert.Equal(new DriftIssue(DriftKind.ExitNodeChanged, "Exit node changed",
            "Tailscale is using a different exit node. Reconnect to the selected device.",
            DriftAction.Reconnect, DriftAction.PickExitNode), drift);
        Assert.Null(watchdog.Evaluate(VpnMode.Tailscale, snapshot, classification, Harness.WithExitNode.Tailscale.ExitNode));
        Assert.Null(watchdog.Evaluate(VpnMode.Tailscale, snapshot, classification, new ExitNodeSetting()));
    }

    [Fact]
    public void Grace_period_after_a_disturbance_suppresses_drift()
    {
        var watchdog = new Watchdog(_time);
        watchdog.NotifyDisturbance();
        var mixed = Snapshots.Make(egress: EgressKind.Split);

        Assert.Null(Evaluate(watchdog, VpnMode.Astrill, mixed));
        _time.Advance(Watchdog.Grace);
        Assert.Equal(DriftKind.Mixed, Evaluate(watchdog, VpnMode.Astrill, mixed)?.Kind);
    }

    [Fact]
    public void Incomplete_snapshot_reports_nothing()
    {
        var watchdog = new Watchdog(_time);

        Assert.Null(Evaluate(watchdog, VpnMode.Astrill, Snapshots.Make(egress: EgressKind.Split, errors: ["routes"])));
    }
}
