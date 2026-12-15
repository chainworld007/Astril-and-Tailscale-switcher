using System.Text.Json;
using TunnelSwitch.App.Hosting;
using TunnelSwitch.App.Presentation;
using TunnelSwitch.Core.Ipc;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Windows.Startup;

namespace TunnelSwitch.App.Tests;

public class SafetyTests
{
    [Theory]
    [InlineData("--status --mode direct")]
    [InlineData("--status --probe")]
    [InlineData("--probe --uninstall-cleanup")]
    [InlineData("--mode direct --mode astrill")]
    [InlineData("--gallery --export")]
    [InlineData("--state direct")]
    [InlineData("--ip")]
    [InlineData("--json --mode tailscale")]
    [InlineData("--background --mode astrill")]
    public void Ambiguous_or_incomplete_commands_are_rejected(string line) =>
        Assert.NotNull(CommandLineOptions.Parse(line.Split(' ')).Error);

    [Fact]
    public void Status_is_a_standalone_read_only_verb() =>
        Assert.Equal(new CommandLineOptions { Status = true }, CommandLineOptions.Parse(["--status"]));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"command":"ShowWindow","command":"GetStatus"}""")]
    public void Pipe_requires_one_explicit_command(string json) => Assert.False(PipeProtocol.TryDecodeRequest(json, out _));

    [Fact]
    public void Scheduled_task_registration_refuses_a_development_path_before_calling_windows()
    {
        var target = Path.Combine(Path.GetTempPath(), "TunnelSwitch.exe");
        Assert.Throws<System.Security.SecurityException>(() => new ScheduledTaskManager().Install(target));
    }

    [Fact]
    public void Stale_preference_does_not_light_a_disconnected_tile_or_show_verified()
    {
        var state = GalleryStates.All.Single(g => g.Name == "drift-astrill-dropped");
        var view = StatusPresenter.Present(state.Snapshot with { Drift = null }, state.Settings, GalleryStates.Now);
        Assert.Equal("Your traffic is direct", view.Status.Headline);
        Assert.Equal(TileState.Off, view.Astrill.State);
        Assert.Equal(TrayGlyph.Direct, view.Tray.Glyph);
    }

    [Fact]
    public void Successful_refresh_updates_a_previously_unverified_connection()
    {
        var state = GalleryStates.All.Single(g => g.Name == "astrill-on");
        var view = StatusPresenter.Present(state.Snapshot with { State = new IdleState(VpnMode.Astrill, false) },
            state.Settings, GalleryStates.Now);
        Assert.Equal("IPv4 routes use Astrill", view.Status.Headline);
        Assert.True(view.Status.Verified);
    }

    [Fact]
    public void Diagnostics_include_the_route_but_omit_addresses_names_and_failure_details()
    {
        var state = GalleryStates.All.Single(g => g.Name == "tailscale-on");
        var json = Diagnostics.Serialize(state.Snapshot with
        {
            State = new FailedState(VpnMode.Astrill, "Stage", "sensitive details", null, false),
        });
        using var report = JsonDocument.Parse(json);
        Assert.Equal("Tailscale", report.RootElement.GetProperty("route").GetProperty("egress").GetString());
        Assert.True(report.RootElement.GetProperty("tailscale").GetProperty("exitNodeOnline").GetBoolean());
        Assert.DoesNotContain("sensitive details", json);
        Assert.DoesNotContain("home-pc", json);
        Assert.DoesNotContain("100.101.", json);
        Assert.DoesNotContain("198.51.", json);
        Assert.DoesNotContain("CNTRL", json);
    }
}
