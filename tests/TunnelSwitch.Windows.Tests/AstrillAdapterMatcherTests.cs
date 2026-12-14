using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Windows.Astrill;

namespace TunnelSwitch.Windows.Tests;

public class AstrillAdapterMatcherTests
{
    private static readonly Guid Registered = Guid.Parse("a6faee36-3f6e-4b2a-9e08-750de4de0f26");
    private static readonly AdapterCandidate WiFi = new(Guid.NewGuid(), "Wi-Fi", "Intel(R) Wi-Fi 7 BE200", true);
    private static readonly AdapterCandidate AstrillUp = new(Registered, "Astrill VPN", "Wintun Userspace Tunnel", true);

    [Fact]
    public void Unrelated_named_wintun_device_is_not_treated_as_a_numeric_duplicate()
    {
        var unrelated = new AdapterCandidate(Guid.NewGuid(), "Astrill VPN Backup", "Wintun Userspace Tunnel", false);
        Assert.False(AstrillAdapterMatcher.IsAstrill(unrelated, "Astrill VPN", Registered));
    }

    [Fact]
    public void Registered_adapter_that_is_up_is_healthy()
    {
        var info = AstrillAdapterMatcher.Summarize([WiFi, AstrillUp], "Astrill VPN", Registered);

        Assert.Equal(new AdapterInfo(AdapterStatus.Up, Registered, Registered, 1, "Astrill VPN"), info);
        Assert.True(info.Healthy);
    }

    [Fact]
    public void No_matching_adapter_is_missing()
    {
        var info = AstrillAdapterMatcher.Summarize([WiFi], "Astrill VPN", Registered);

        Assert.Equal(new AdapterInfo(AdapterStatus.Missing, null, Registered, 0, null), info);
    }

    [Fact]
    public void A_recreated_adapter_with_a_new_guid_is_found_by_name_on_wintun()
    {
        var recreated = new AdapterCandidate(Guid.NewGuid(), "Astrill VPN", "Wintun Userspace Tunnel", false);

        var info = AstrillAdapterMatcher.Summarize([WiFi, recreated], "Astrill VPN", Registered);

        Assert.Equal(AdapterStatus.Down, info.Status);
        Assert.Equal(recreated.Id, info.Guid);
    }

    [Fact]
    public void A_non_wintun_adapter_named_like_astrill_is_ignored()
    {
        var impostor = new AdapterCandidate(Guid.NewGuid(), "Astrill VPN", "Realtek USB GbE", true);

        var info = AstrillAdapterMatcher.Summarize([impostor], "Astrill VPN", Registered);

        Assert.Equal(AdapterStatus.Missing, info.Status);
    }

    [Fact]
    public void Duplicates_are_counted_and_the_registered_one_is_primary()
    {
        var duplicate = new AdapterCandidate(Guid.NewGuid(), "Astrill VPN 2", "Wintun Userspace Tunnel #2", false);

        var info = AstrillAdapterMatcher.Summarize([duplicate, AstrillUp], "Astrill VPN", Registered);

        Assert.Equal(2, info.Count);
        Assert.Equal(Registered, info.Guid);
        Assert.False(info.Healthy);
    }

    [Theory]
    [InlineData("{6F9B2B4C-1A2B-4C3D-8E9F-0A1B2C3D4E5F}\r\n", "6f9b2b4c-1a2b-4c3d-8e9f-0a1b2c3d4e5f")]
    [InlineData("Adapter created: 6f9b2b4c-1a2b-4c3d-8e9f-0a1b2c3d4e5f", "6f9b2b4c-1a2b-4c3d-8e9f-0a1b2c3d4e5f")]
    public void Tapctl_output_yields_the_new_guid(string output, string expected)
    {
        Assert.Equal(Guid.Parse(expected), AstrillAdapterMatcher.ParseTapctlGuid(output));
    }

    [Fact]
    public void Tapctl_output_without_a_guid_yields_null()
    {
        Assert.Null(AstrillAdapterMatcher.ParseTapctlGuid("Error: Access is denied."));
    }
}
