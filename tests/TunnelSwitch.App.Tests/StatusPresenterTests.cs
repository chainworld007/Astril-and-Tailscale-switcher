using TunnelSwitch.App.Presentation;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;

namespace TunnelSwitch.App.Tests;

/// <summary>Each row of the section 7 copy table, through the same presenter the window binds to.</summary>
public class StatusPresenterTests
{
    private static HomeView Present(string state)
    {
        var gallery = GalleryStates.All.Single(s => s.Name == state);
        return StatusPresenter.Present(gallery.Snapshot, gallery.Settings, GalleryStates.Now);
    }

    [Fact]
    public void Astrill_on()
    {
        var view = Present("astrill-on");

        Assert.Equal(new StatusView("IPv4 routes use Astrill", StatusTone.Astrill, "203.0.113.24", "Japan", "Verified", true,
            "WireGuard · connected 01:12:45"), view.Status);
        Assert.Equal(TileState.On, view.Astrill.State);
        Assert.Equal("Astrill, on", view.Astrill.AutomationName);
        Assert.Equal(TileState.Off, view.Tailscale.State);
        Assert.Equal("via home-pc ▾", view.Tailscale.Subtitle);
        Assert.Equal(new FooterView("Turn both off", UiAction.SwitchDirect, true), view.Footer);
        Assert.Equal(new TrayView(TrayGlyph.Astrill, null, false, "Tunnel Switch: Astrill · 203.0.113.24"), view.Tray);
    }

    [Fact]
    public void Astrill_on_health_rows_match_the_sketch()
    {
        var view = Present("astrill-on");

        Assert.Equal(
        [
            new ActivityRow(ActivityIcon.Ok, "Tunnel", "WireGuard running"),
            new ActivityRow(ActivityIcon.Ok, "Adapter", "Astrill VPN up"),
            new ActivityRow(ActivityIcon.Ok, "Route", "IPv4 through Astrill"),
            new ActivityRow(ActivityIcon.Ok, "Tailscale service", "stopped"),
        ], view.Activity);
    }

    [Fact]
    public void Tailscale_on()
    {
        var view = Present("tailscale-on");

        Assert.Equal("IPv4 routes use Tailscale", view.Status.Headline);
        Assert.Equal("Exit node home-pc · connected 00:03:10", view.Status.Meta);
        Assert.Equal(TileState.On, view.Tailscale.State);
    }

    [Fact]
    public void Changed_exit_node_is_not_verified_even_before_watchdog_notification()
    {
        var gallery = GalleryStates.All.Single(g => g.Name == "tailscale-on");
        var settings = new AppSettings { Tailscale = new TailscaleSettings { ExitNode = new ExitNodeSetting { Id = "another" } } };
        var view = StatusPresenter.Present(gallery.Snapshot, settings, GalleryStates.Now);
        Assert.False(view.Status.Verified);
        Assert.Equal(("Exit node changed", UiAction.Repair, UiAction.PickExitNode),
            (view.Status.Headline, view.Status.Action, view.Status.SecondaryAction));
        Assert.Equal("another device online", view.Activity[1].Value);
    }

    [Fact]
    public void Uncertain_first_launch_offers_explicit_choices_instead_of_startup_countdown()
    {
        var gallery = GalleryStates.All.Single(g => g.Name == "direct");
        var view = StatusPresenter.Present(gallery.Snapshot with { State = new AwaitingModeChoiceState() },
            gallery.Settings, GalleryStates.Now);
        Assert.Equal("Choose a connection", view.Status.Headline);
        Assert.False(view.Status.Verified);
        Assert.Equal(new FooterView("Turn both off", UiAction.SwitchDirect, true), view.Footer);
    }

    [Fact]
    public void Connected_not_verified()
    {
        var view = Present("not-verified");

        Assert.Equal(new StatusView("Connected to Astrill (not verified)", StatusTone.Astrill, null, null, "Not verified", false,
            "Traffic is routed through Astrill, but public IP check failed."), view.Status);
    }

    [Fact]
    public void Direct()
    {
        var view = Present("direct");

        Assert.Equal(new StatusView("No VPN. Traffic is direct", StatusTone.Direct, "192.0.2.45", "China", null, false, "Your real IP"), view.Status);
        Assert.False(view.Footer.Enabled);
        Assert.Equal(new ActivityRow(ActivityIcon.Ok, "Route", "direct via Wi-Fi"), view.Activity[2]);
    }

    [Fact]
    public void Waiting_for_network_offers_stay_direct()
    {
        var view = Present("waiting-for-network");

        Assert.Equal("Waiting for network…", view.Status.Headline);
        Assert.Equal("Will restore Astrill once online.", view.Status.Meta);
        Assert.Equal(("Stay Direct", UiAction.StayDirect), (view.Status.ActionLabel, view.Status.Action));
        Assert.Equal(new FooterView("Stay Direct", UiAction.StayDirect, true), view.Footer);
    }

    [Fact]
    public void No_network()
    {
        var view = Present("no-network");

        Assert.Equal(new StatusView("No network connection", StatusTone.Warning, null, null, null, false,
            "Reconnect Wi-Fi or Ethernet to check VPN status."), view.Status);
        Assert.False(view.Tray.NeedsAttention);
    }

    [Fact]
    public void Switching_shows_stage_and_elapsed_time_and_blocks_the_other_tile()
    {
        var view = Present("switching");

        Assert.Equal("Switching to Tailscale…", view.Status.Headline);
        Assert.Equal("Start Tailscale · 9.0 s", view.Status.Meta);
        Assert.Equal(new FooterView("Cancel", UiAction.Cancel, true), view.Footer);
        Assert.Equal((TileState.Switching, "Connecting…", false), (view.Tailscale.State, view.Tailscale.PillText, view.Tailscale.Blocked));
        Assert.True(view.Astrill.Blocked);
        Assert.Equal(
        [
            new ActivityRow(ActivityIcon.Ok, "Turn off Astrill", "3.4 s"),
            new ActivityRow(ActivityIcon.Running, "Start Tailscale", "5.6 s"),
            new ActivityRow(ActivityIcon.Pending, "Connect to exit node", ""),
            new ActivityRow(ActivityIcon.Pending, "Verify", ""),
        ], view.Activity);
        Assert.Equal(TrayGlyph.Tailscale, view.Tray.SwitchingTo);
    }

    [Fact]
    public void Returned_after_a_failed_switch()
    {
        var view = Present("returned");

        Assert.Equal(new StatusView("Couldn't switch to Tailscale", StatusTone.Warning, "203.0.113.24", "Japan", null, false,
            "Exit node home-pc is offline. Went back to Astrill.", "Retry", UiAction.Retry, VpnMode.Tailscale), view.Status);
        Assert.Equal(TileState.Failed, view.Tailscale.State);
        Assert.Equal("Failed", view.Tailscale.PillText);
        Assert.Equal(TileState.On, view.Astrill.State);
        Assert.True(view.Tray.NeedsAttention);
    }

    [Fact]
    public void Failure_shows_observed_direct_traffic_and_unknown_when_probes_fail()
    {
        var gallery = GalleryStates.All.Single(g => g.Name == "direct");
        var failed = gallery.Snapshot with { State = new FailedState(VpnMode.Astrill, "Stop", "Service failed", null, true) };
        var direct = StatusPresenter.Present(failed, gallery.Settings, GalleryStates.Now);
        Assert.Equal("Traffic is direct. Service failed.", direct.Status.Meta);
        var unknown = StatusPresenter.Present(failed with { System = failed.System! with { ProbeErrors = ["routes"] } },
            gallery.Settings, GalleryStates.Now);
        Assert.Equal("Current connection unknown. Service failed.", unknown.Status.Meta);
        Assert.False(unknown.Status.Verified);
    }

    [Fact]
    public void Return_that_also_failed_says_traffic_is_direct()
    {
        var snapshot = new AppSnapshot(new FailedState(VpnMode.Astrill, "Connect Astrill", "Astrill's tunnel process hasn't started.",
            VpnMode.Direct, true), VpnMode.Direct, null, null, null, null);

        var view = StatusPresenter.Present(snapshot, new AppSettings(), GalleryStates.Now);

        Assert.Equal("Couldn't switch to Astrill", view.Status.Headline);
        Assert.Equal("Astrill's tunnel process hasn't started. Couldn't go back either, so traffic is direct.", view.Status.Meta);
        Assert.Equal(StatusTone.Error, view.Status.Tone);
    }

    [Fact]
    public void Drift_astrill_dropped_offers_reconnect()
    {
        var view = Present("drift-astrill-dropped");

        Assert.Equal(("Astrill dropped", "Your traffic is direct."), (view.Status.Headline, view.Status.Meta));
        Assert.Equal(("Reconnect", UiAction.Repair), (view.Status.ActionLabel, view.Status.Action));
        Assert.True(view.Tray.NeedsAttention);
    }

    [Fact]
    public void Exit_node_offline_offers_back_to_astrill_and_pick_another()
    {
        var view = Present("exit-node-offline");

        Assert.Equal(("Back to Astrill", UiAction.BackToAstrill), (view.Status.ActionLabel, view.Status.Action));
        Assert.Equal(("Pick another", UiAction.PickExitNode), (view.Status.SecondaryLabel, view.Status.SecondaryAction));
        Assert.Equal(new ActivityRow(ActivityIcon.Fail, "Exit node", "home-pc offline"), view.Activity[1]);
    }

    [Fact]
    public void Startup_countdown_offers_stay_direct()
    {
        var view = Present("startup-countdown");

        Assert.Equal("Restoring Astrill in 4 s", view.Status.Headline);
        Assert.Equal(UiAction.StayDirect, view.Status.Action);
    }

    [Fact]
    public void Missing_tailscale_tile_says_not_installed()
    {
        var view = Present("tailscale-not-installed");

        Assert.Equal((TileState.NotInstalled, "Not installed", "Not installed"),
            (view.Tailscale.State, view.Tailscale.Subtitle, view.Tailscale.PillText));
        Assert.Equal(new ActivityRow(ActivityIcon.Ok, "Tailscale service", "not installed"), view.Activity[3]);
    }

    [Fact]
    public void Tailscale_tile_without_an_exit_node_asks_for_one()
    {
        var gallery = GalleryStates.All.Single(s => s.Name == "astrill-on");

        var view = StatusPresenter.Present(gallery.Snapshot, new AppSettings(), GalleryStates.Now);

        Assert.Equal("Pick an exit node ▾", view.Tailscale.Subtitle);
    }

    [Fact]
    public void Unknown_system_shows_checking_rows()
    {
        var view = StatusPresenter.Present(new StateStore().Current, new AppSettings(), GalleryStates.Now);

        Assert.All(view.Activity, row => Assert.Equal((ActivityIcon.Pending, "checking…"), (row.Icon, row.Value)));
    }

    [Theory]
    [InlineData(0, "00:00:00")]
    [InlineData(4365, "01:12:45")]
    [InlineData(90061, "25:01:01")]
    [InlineData(-5, "00:00:00")]
    public void Uptime_is_hours_minutes_seconds(int seconds, string expected)
    {
        Assert.Equal(expected, StatusPresenter.FormatUptime(TimeSpan.FromSeconds(seconds)));
    }

    [Theory]
    [InlineData(3.44, "3.4 s")]
    [InlineData(9.96, "10.0 s")]
    [InlineData(12.6, "13 s")]
    public void Durations_use_one_decimal_below_ten_seconds(double seconds, string expected)
    {
        Assert.Equal(expected, StatusPresenter.FormatSeconds(TimeSpan.FromSeconds(seconds)));
    }

    [Fact]
    public void Every_gallery_state_has_a_headline_and_four_activity_rows()
    {
        foreach (var state in GalleryStates.All)
        {
            var view = StatusPresenter.Present(state.Snapshot, state.Settings, GalleryStates.Now);
            Assert.False(string.IsNullOrWhiteSpace(view.Status.Headline), state.Name);
            Assert.Equal(4, view.Activity.Count);
        }
    }
}
