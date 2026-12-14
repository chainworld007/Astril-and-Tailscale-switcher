using TunnelSwitch.Core.Model;
using TunnelSwitch.Windows.Network;

namespace TunnelSwitch.Windows.Tests;

public class RouteClassifierTests
{
    private static readonly Guid AstrillGuid = Guid.Parse("a6faee36-3f6e-4b2a-9e08-750de4de0f26");

    private static readonly InterfaceInfo WiFi = new(12, "Wi-Fi", "Intel(R) Wi-Fi 7 BE200", Guid.NewGuid(), InterfaceKind.Physical, true);
    private static readonly InterfaceInfo Astrill = new(15, "Astrill VPN", "Wintun Userspace Tunnel", AstrillGuid, InterfaceKind.Astrill, true);
    private static readonly InterfaceInfo Tailscale = new(22, "Tailscale", "Tailscale Tunnel", Guid.NewGuid(), InterfaceKind.Tailscale, true);

    private static readonly Dictionary<uint, InterfaceInfo> Interfaces = new()
    {
        [WiFi.Index] = WiFi,
        [Astrill.Index] = Astrill,
        [Tailscale.Index] = Tailscale,
    };

    private static readonly RouteEntry WiFiDefault = new("0.0.0.0", 0, WiFi.Index, 0);

    [Theory]
    [InlineData("Astrill VPN", "Wintun Userspace Tunnel", false, InterfaceKind.Astrill)]
    [InlineData("Astrill VPN 2", "Wintun Userspace Tunnel #2", false, InterfaceKind.Astrill)]
    [InlineData("Tailscale", "Tailscale Tunnel", false, InterfaceKind.Tailscale)]
    [InlineData("Wi-Fi", "Intel(R) Wi-Fi 7 BE200", false, InterfaceKind.Physical)]
    [InlineData("vEthernet (External)", "Hyper-V Virtual Ethernet Adapter", false, InterfaceKind.Physical)]
    [InlineData("OpenVPN Connect", "TAP-Windows Adapter V9", false, InterfaceKind.OtherTunnel)]
    [InlineData("Loopback Pseudo-Interface 1", "Software Loopback Interface 1", true, InterfaceKind.Loopback)]
    public void Interfaces_are_classified_by_guid_name_and_description(string name, string description, bool loopback, InterfaceKind expected)
    {
        Assert.Equal(expected, RouteClassifier.ClassifyInterface(name, description, null, loopback, "Astrill VPN", AstrillGuid));
    }

    [Fact]
    public void Another_vpn_is_never_reported_as_physical_egress()
    {
        Assert.NotEqual(EgressKind.Physical, RouteClassifier.ToEgress(InterfaceKind.OtherTunnel));
    }

    [Fact]
    public void Registered_guid_identifies_astrill_even_after_a_rename()
    {
        Assert.Equal(InterfaceKind.Astrill,
            RouteClassifier.ClassifyInterface("Ethernet 5", "Wintun Userspace Tunnel", AstrillGuid, false, "Astrill VPN", AstrillGuid));
    }

    [Fact]
    public void All_targets_through_astrill_is_astrill_egress_with_a_physical_default_route()
    {
        var state = RouteClassifier.Classify(
            [("1.1.1.1", Astrill), ("8.8.8.8", Astrill), ("9.9.9.9", Astrill)],
            [WiFiDefault, new RouteEntry("0.0.0.0", 1, Astrill.Index, 0), new RouteEntry("128.0.0.0", 1, Astrill.Index, 0)],
            Interfaces);

        Assert.Equal(EgressKind.Astrill, state.Egress);
        Assert.True(state.HasPhysicalDefaultRoute);
        Assert.Equal("Astrill VPN", state.InterfaceName);
        Assert.Equal(3, state.Targets.Count);
    }

    [Fact]
    public void Targets_that_disagree_are_split()
    {
        var state = RouteClassifier.Classify(
            [("1.1.1.1", Astrill), ("8.8.8.8", WiFi), ("9.9.9.9", Astrill)], [WiFiDefault], Interfaces);

        Assert.Equal(EgressKind.Split, state.Egress);
        Assert.Null(state.InterfaceName);
    }

    [Fact]
    public void A_target_with_no_route_does_not_make_the_result_split()
    {
        var state = RouteClassifier.Classify(
            [("1.1.1.1", Tailscale), ("8.8.8.8", null), ("9.9.9.9", Tailscale)], [WiFiDefault], Interfaces);

        Assert.Equal(EgressKind.Tailscale, state.Egress);
        Assert.Equal(EgressKind.None, state.Targets[1].Kind);
    }

    [Fact]
    public void No_routes_at_all_is_offline()
    {
        var state = RouteClassifier.Classify([("1.1.1.1", null), ("8.8.8.8", null), ("9.9.9.9", null)], [], Interfaces);

        Assert.Equal(EgressKind.None, state.Egress);
        Assert.False(state.HasPhysicalDefaultRoute);
    }

    [Fact]
    public void A_default_route_on_a_down_interface_does_not_count_as_physical_connectivity()
    {
        var down = WiFi with { Up = false };
        var state = RouteClassifier.Classify([("1.1.1.1", null)], [WiFiDefault], new Dictionary<uint, InterfaceInfo> { [down.Index] = down });

        Assert.False(state.HasPhysicalDefaultRoute);
    }

    [Fact]
    public void A_tunnel_default_route_is_not_physical_connectivity()
    {
        var state = RouteClassifier.Classify(
            [("1.1.1.1", Tailscale)], [new RouteEntry("0.0.0.0", 0, Tailscale.Index, 0)], Interfaces);

        Assert.False(state.HasPhysicalDefaultRoute);
    }
}
