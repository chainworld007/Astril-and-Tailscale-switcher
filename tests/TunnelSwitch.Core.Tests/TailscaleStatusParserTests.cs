using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.Core.Tests;

public class TailscaleStatusParserTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Fact]
    public void Parses_backend_self_peers_and_active_exit_node()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        Assert.Equal(TailscaleBackend.Running, status.Backend);
        Assert.Equal("laptop", status.Self?.DisplayName);
        Assert.Equal(["home-pc", "pixel-8", "vps-tokyo"], status.Peers.Select(p => p.DisplayName));
        Assert.Equal("nHomePc1CNTRL", status.ExitNode?.Id);
        Assert.True(status.ExitNode?.Online);
        Assert.Equal(["100.101.102.103", "fd7a:115c:a1e0::7"], status.ExitNode?.TailscaleIps);
        Assert.Equal("nHomePc1CNTRL", status.ActiveExitNodePeer?.Id);
        Assert.Equal(["home-pc", "vps-tokyo"], status.ExitNodeOptions.Select(p => p.DisplayName));
        Assert.Empty(status.Health);
    }

    [Fact]
    public void Peer_fields_map_to_the_record()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        var phone = status.Peers.Single(p => p.Id == "nPhone2CNTRL");

        Assert.Equal("pixel-8", phone.HostName);
        Assert.Equal("pixel-8.tail1234.ts.net.", phone.DnsName);
        Assert.Equal(["100.88.1.2"], phone.TailscaleIps);
        Assert.False(phone.Online);
        Assert.False(phone.ExitNodeOption);
        Assert.False(phone.IsActiveExitNode);
        Assert.Equal("android", phone.Os);
        Assert.Equal("100.88.1.2", phone.IPv4);
    }

    [Fact]
    public void Logged_out_status_has_no_peers_and_reports_health()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-needs-login.json"));

        Assert.Equal(TailscaleBackend.NeedsLogin, status.Backend);
        Assert.Empty(status.Peers);
        Assert.Null(status.ExitNode);
        Assert.Equal(["You are logged out."], status.Health);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Invalid_output_throws_FormatException(string json)
    {
        Assert.Throws<FormatException>(() => TailscaleStatusParser.Parse(json));
    }

    [Theory]
    [InlineData("Running", TailscaleBackend.Running)]
    [InlineData("Stopped", TailscaleBackend.Stopped)]
    [InlineData("Starting", TailscaleBackend.Starting)]
    [InlineData("NeedsMachineAuth", TailscaleBackend.NeedsMachineAuth)]
    [InlineData("NoState", TailscaleBackend.NoState)]
    [InlineData("Weird", TailscaleBackend.Unknown)]
    public void Backend_states_map(string value, TailscaleBackend expected)
    {
        Assert.Equal(expected, TailscaleStatusParser.ParseBackend(value));
    }

    [Fact]
    public void Exit_node_resolves_by_stable_id_before_name()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        var peer = ExitNodeResolver.Resolve(status, new ExitNodeSetting { Id = "nVps3CNTRL", Name = "home-pc" });

        Assert.Equal("vps-tokyo", peer?.DisplayName);
    }

    [Fact]
    public void Same_name_replacement_requires_explicit_reselection()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        var pinned = new ExitNodeSetting { Id = "nGone", Name = "HOME-PC" };
        Assert.Null(ExitNodeResolver.Resolve(status, pinned));
        Assert.False(ExitNodeResolver.IsActive(status, pinned));
        var peer = ExitNodeResolver.Resolve(status, new ExitNodeSetting { Name = "HOME-PC" });

        Assert.Equal("nHomePc1CNTRL", peer?.Id);
        Assert.Equal("100.101.102.103", peer?.IPv4);
    }

    [Fact]
    public void Ambiguous_host_names_require_an_id_or_unique_dns_name()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));
        var peer = status.Peers[0];
        var other = peer with { Id = "second", DnsName = "second.example.net." };
        var both = status with { Peers = [peer, other] };
        Assert.Null(ExitNodeResolver.Resolve(both, new ExitNodeSetting { Name = peer.HostName }));
        Assert.Equal(other, ExitNodeResolver.Resolve(both, new ExitNodeSetting { Name = "second.example.net" }));
        Assert.Equal(peer, ExitNodeResolver.Resolve(both, new ExitNodeSetting { Id = peer.Id }));
    }

    [Fact]
    public void Unknown_exit_node_resolves_to_null()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        Assert.Null(ExitNodeResolver.Resolve(status, new ExitNodeSetting { Id = "nGone", Name = "gone" }));
    }

    [Fact]
    public void IsActive_compares_the_configured_node_with_the_active_one()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        Assert.True(ExitNodeResolver.IsActive(status, new ExitNodeSetting { Id = "nHomePc1CNTRL" }));
        Assert.False(ExitNodeResolver.IsActive(status, new ExitNodeSetting { Id = "nVps3CNTRL" }));
    }

    [Fact]
    public void ToSetting_keeps_id_name_and_ipv4()
    {
        var status = TailscaleStatusParser.Parse(Fixture("tailscale-status-exit-node.json"));

        var setting = ExitNodeResolver.ToSetting(status.Peers[0]);

        Assert.Equal(new ExitNodeSetting { Id = "nHomePc1CNTRL", Name = "home-pc", Ip = "100.101.102.103" }, setting);
    }
}
