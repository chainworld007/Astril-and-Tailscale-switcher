using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class ModeClassifierTests
{
    [Theory]
    [InlineData(EgressKind.Physical)]
    [InlineData(EgressKind.None)]
    public void Astrill_down_and_Tailscale_stopped_is_Direct(EgressKind egress)
    {
        var result = ModeClassifier.Classify(Snapshots.Make(egress: egress));

        Assert.Equal(EffectiveMode.Direct, result.Mode);
    }

    [Fact]
    public void Astrill_connected_with_Tailscale_stopped_and_Astrill_egress_is_Astrill()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(astrill: TunnelPhase.Connected, egress: EgressKind.Astrill));

        Assert.Equal(EffectiveMode.Astrill, result.Mode);
    }

    [Fact]
    public void Tailscale_running_with_active_exit_node_and_Tailscale_egress_is_Tailscale()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(
            service: ServiceRunState.Running, exitNode: true, egress: EgressKind.Tailscale));

        Assert.Equal(EffectiveMode.Tailscale, result.Mode);
    }

    [Fact]
    public void Tailscale_running_mesh_only_with_physical_egress_is_Direct()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(service: ServiceRunState.Running, exitNode: false));

        Assert.Equal(EffectiveMode.Direct, result.Mode);
    }

    [Theory]
    [InlineData(EgressKind.Astrill)]
    [InlineData(EgressKind.Tailscale)]
    [InlineData(EgressKind.Physical)]
    public void Astrill_connected_while_Tailscale_service_runs_is_Mixed(EgressKind egress)
    {
        var result = ModeClassifier.Classify(Snapshots.Make(
            astrill: TunnelPhase.Connected, service: ServiceRunState.Running, egress: egress));

        Assert.Equal(EffectiveMode.Mixed, result.Mode);
    }

    [Fact]
    public void Split_egress_is_Mixed_even_when_tunnel_state_looks_clean()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(egress: EgressKind.Split));

        Assert.Equal(EffectiveMode.Mixed, result.Mode);
    }

    [Fact]
    public void Astrill_connected_but_physical_egress_disagrees_and_is_Mixed()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(astrill: TunnelPhase.Connected, egress: EgressKind.Physical));

        Assert.Equal(EffectiveMode.Mixed, result.Mode);
    }

    [Fact]
    public void Exit_node_set_but_physical_egress_disagrees_and_is_Mixed()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(
            service: ServiceRunState.Running, exitNode: true, egress: EgressKind.Physical));

        Assert.Equal(EffectiveMode.Mixed, result.Mode);
    }

    [Fact]
    public void Tunnel_egress_without_any_tunnel_reporting_connected_is_Mixed()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(egress: EgressKind.Tailscale));

        Assert.Equal(EffectiveMode.Mixed, result.Mode);
    }

    [Fact]
    public void Astrill_connecting_with_Astrill_egress_counts_as_Astrill()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(astrill: TunnelPhase.Connecting, egress: EgressKind.Astrill));

        Assert.Equal(EffectiveMode.Astrill, result.Mode);
    }

    [Fact]
    public void Failed_probe_is_Unknown_and_names_the_probe()
    {
        var result = ModeClassifier.Classify(Snapshots.Make(errors: ["routes"]));

        Assert.Equal(EffectiveMode.Unknown, result.Mode);
        Assert.Equal("Couldn't read: routes", result.Reason);
    }
}
