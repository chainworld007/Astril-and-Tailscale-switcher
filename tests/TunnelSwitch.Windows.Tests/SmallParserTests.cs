using System.Text;
using TunnelSwitch.Windows.Ipc;
using TunnelSwitch.Windows.Network;
using TunnelSwitch.Windows.Shell;
using TunnelSwitch.Windows.Startup;

namespace TunnelSwitch.Windows.Tests;

public class PublicIpParserTests
{
    [Fact]
    public void Cloudflare_trace_gives_ip_and_country()
    {
        const string trace = "fl=123abc\nh=www.cloudflare.com\nip=203.0.113.24\nts=1765720000.123\nvisit_scheme=https\nloc=JP\ntls=TLSv1.3\n";

        Assert.True(PublicIpParsers.TryParseCloudflareTrace(trace, out var ip, out var country));
        Assert.Equal("203.0.113.24", ip);
        Assert.Equal("JP", country);
        Assert.Equal("Japan", PublicIpParsers.CountryName(country));
    }

    [Fact]
    public void Cloudflare_trace_with_an_ipv6_address_is_rejected()
    {
        Assert.False(PublicIpParsers.TryParseCloudflareTrace("ip=2001:db8::1\nloc=US\n", out _, out _));
    }

    [Fact]
    public void Unknown_cloudflare_location_is_dropped()
    {
        Assert.True(PublicIpParsers.TryParseCloudflareTrace("ip=198.51.100.7\nloc=XX\n", out _, out var country));
        Assert.Null(country);
    }

    [Theory]
    [InlineData("""{"ip":"198.51.100.7"}""", "198.51.100.7")]
    [InlineData("""{"ip":"2001:db8::1"}""", null)]
    [InlineData("<html>", null)]
    public void Ipify_json_gives_an_ipv4_address(string json, string? expected)
    {
        var ok = PublicIpParsers.TryParseIpify(json, out var ip);

        Assert.Equal(expected is not null, ok);
        Assert.Equal(expected, ip);
    }
}

public class ScheduledTaskTests
{
    private const string Sid = "S-1-5-21-1000-2000-3000-1001";

    [Fact]
    public void GrantExecute_adds_one_ace_at_the_start_of_the_dacl()
    {
        var updated = ScheduledTaskManager.GrantExecute("O:BAG:SYD:AI(A;;FA;;;BA)(A;;FA;;;SY)", Sid);

        Assert.Equal($"O:BAG:SYD:AI(A;;FRFX;;;{Sid})(A;;FA;;;BA)(A;;FA;;;SY)", updated);
    }

    [Fact]
    public void GrantExecute_is_idempotent()
    {
        var once = ScheduledTaskManager.GrantExecute("O:BAG:SYD:(A;;FA;;;BA)", Sid);

        Assert.Equal(once, ScheduledTaskManager.GrantExecute(once, Sid));
    }

    [Fact]
    public void GrantExecute_does_not_duplicate_the_ace_in_the_hex_form_windows_returns()
    {
        var stored = $"O:BAG:SYD:AI(A;;0x1200a9;;;{Sid})(A;;FA;;;BA)(A;;FA;;;SY)";

        Assert.Equal(stored, ScheduledTaskManager.GrantExecute(stored, Sid));
    }

    [Theory]
    [InlineData("O:BAG:SYD:(A;;FRFX;;;{0})(A;;FA;;;BA)", true)]
    [InlineData("O:BAG:SYD:AI(A;;0x1200a9;;;{0})(A;;FA;;;BA)", true)]
    [InlineData("O:BAG:SYD:(A;;FA;;;{0})", true)]
    [InlineData("O:BAG:SYD:(A;;GA;;;{0})", true)]
    [InlineData("O:BAG:SYD:(A;;GRGX;;;{0})", true)]
    [InlineData("O:BAG:SYD:(A;;FR;;;{0})", false)]
    [InlineData("O:BAG:SYD:(A;;FA;;;BA)(A;;FA;;;SY)", false)]
    [InlineData("O:BAG:SYD:(D;;FX;;;{0})(A;;FRFX;;;{0})", false)]
    [InlineData("O:BAG:SYD:(A;IO;FRFX;;;{0})", false)]
    [InlineData("O:BAG:SY", false)]
    [InlineData("not an SDDL string", false)]
    public void HasRunAccess_requires_an_explicit_read_and_execute_grant(string format, bool expected)
    {
        Assert.Equal(expected, ScheduledTaskManager.HasRunAccess(string.Format(format, Sid), Sid));
    }

    [Fact]
    public void GrantExecute_creates_a_dacl_when_there_is_none()
    {
        Assert.Equal($"O:BAG:SYD:(A;;FRFX;;;{Sid})", ScheduledTaskManager.GrantExecute("O:BAG:SY", Sid));
    }

    [Fact]
    public void Task_targets_velopack_current_exe_instead_of_the_stub()
    {
        var target = ScheduledTaskManager.ResolveTaskTarget(
            @"C:\Program Files\TunnelSwitch\TunnelSwitch.exe",
            path => path == @"C:\Program Files\TunnelSwitch\current\TunnelSwitch.exe");

        Assert.Equal(@"C:\Program Files\TunnelSwitch\current\TunnelSwitch.exe", target);
    }

    [Fact]
    public void Task_keeps_the_exe_when_it_already_runs_from_current()
    {
        const string path = @"C:\Program Files\TunnelSwitch\current\TunnelSwitch.exe";

        Assert.Equal(path, ScheduledTaskManager.ResolveTaskTarget(path, _ => false));
    }
}

public class TrayPlacementTests
{
    private static readonly PixelRect Monitor = new(0, 0, 2560, 1600);

    [Theory]
    [InlineData(0, 0, 2560, 1552, TaskbarEdge.Bottom)]
    [InlineData(0, 48, 2560, 1600, TaskbarEdge.Top)]
    [InlineData(72, 0, 2560, 1600, TaskbarEdge.Left)]
    [InlineData(0, 0, 2488, 1600, TaskbarEdge.Right)]
    [InlineData(0, 0, 2560, 1600, TaskbarEdge.Bottom)]
    public void Taskbar_edge_is_where_the_work_area_shrinks(int l, int t, int r, int b, TaskbarEdge expected)
    {
        Assert.Equal(expected, TrayPlacement.FindTaskbarEdge(Monitor, new PixelRect(l, t, r, b)));
    }

    [Fact]
    public void Popup_sits_above_a_bottom_taskbar_at_the_right()
    {
        var area = new MonitorArea(Monitor, new PixelRect(0, 0, 2560, 1552), 144);

        Assert.Equal((2560 - 630 - 18, 1552 - 840 - 18), TrayPlacement.PlacePopup(area, 630, 840, 18));
    }

    [Fact]
    public void Popup_sits_right_of_a_left_taskbar()
    {
        var area = new MonitorArea(Monitor, new PixelRect(72, 0, 2560, 1600), 96);

        Assert.Equal((72 + 12, 1600 - 560 - 12), TrayPlacement.PlacePopup(area, 420, 560, 12));
    }

    [Fact]
    public void Popup_is_clamped_inside_a_small_work_area_on_a_secondary_monitor()
    {
        var area = new MonitorArea(new PixelRect(-1280, 0, 0, 720), new PixelRect(-1280, 0, 0, 680), 96);

        var (x, y) = TrayPlacement.PlacePopup(area, 420, 800, 12);

        Assert.Equal(-420 - 12, x);
        Assert.Equal(0, y);
    }
}

public class PipeLineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reads_one_line_and_trims_carriage_return()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("{\"command\":\"ShowWindow\"}\r\nextra"));

        Assert.Equal("{\"command\":\"ShowWindow\"}", await PipeLines.ReadLineAsync(stream, 256, Ct));
    }

    [Fact]
    public async Task Overlong_line_is_rejected()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 300) + "\n"));

        Assert.Null(await PipeLines.ReadLineAsync(stream, 256, Ct));
    }

    [Fact]
    public async Task Written_line_reads_back()
    {
        using var stream = new MemoryStream();
        await PipeLines.WriteLineAsync(stream, "hello", Ct);
        stream.Position = 0;

        Assert.Equal("hello", await PipeLines.ReadLineAsync(stream, 256, Ct));
    }
}

public class KnownPathsTests
{
    [Fact]
    public void Program_files_paths_are_trusted_locations()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        Assert.True(KnownPaths.IsUnderProgramFiles(Path.Combine(programFiles, "Tailscale", "tailscale.exe")));
    }

    [Theory]
    [InlineData(@"C:\Users\Public\tailscale.exe")]
    [InlineData(@"C:\Program Files Evil\tailscale.exe")]
    public void Other_paths_are_not(string path)
    {
        Assert.False(KnownPaths.IsUnderProgramFiles(path));
    }

    [Fact]
    public void Traversal_out_of_program_files_is_not_trusted()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        Assert.False(KnownPaths.IsUnderProgramFiles(Path.Combine(programFiles, "..", "Users", "x.exe")));
    }
}
