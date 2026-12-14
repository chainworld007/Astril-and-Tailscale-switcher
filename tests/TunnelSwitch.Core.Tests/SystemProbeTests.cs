using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class SystemProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, AdapterStatus.Down, EgressKind.Physical, TunnelPhase.Disconnected)]
    [InlineData(false, AdapterStatus.Up, EgressKind.Astrill, TunnelPhase.Disconnecting)]
    [InlineData(true, AdapterStatus.Down, EgressKind.Physical, TunnelPhase.Connecting)]
    [InlineData(true, AdapterStatus.Up, EgressKind.Physical, TunnelPhase.Connecting)]
    [InlineData(true, AdapterStatus.Up, EgressKind.Astrill, TunnelPhase.Connected)]
    public void Astrill_phase_comes_from_tunnel_process_adapter_and_routes(
        bool tunnel, AdapterStatus adapter, EgressKind egress, TunnelPhase expected)
    {
        Assert.Equal(expected, SystemProbe.DerivePhase(tunnel, adapter, egress));
    }

    [Fact]
    public async Task Captures_astrill_mode_as_connected()
    {
        var system = new FakeSystem().InAstrillMode();
        var probe = new SystemProbe(system.Ports, new PublicIpCache(), TimeProvider.System);

        var snapshot = await probe.CaptureAsync(Ct);

        Assert.True(snapshot.IsComplete);
        Assert.Equal(TunnelPhase.Connected, snapshot.Astrill.Phase);
        Assert.Equal(DateTimeOffset.UnixEpoch, snapshot.Astrill.ConnectedSince);
        Assert.Equal(EffectiveMode.Astrill, ModeClassifier.Classify(snapshot).Mode);
    }

    [Fact]
    public async Task Captures_tailscale_status_only_while_the_service_runs()
    {
        var system = new FakeSystem().InTailscaleMode();
        var probe = new SystemProbe(system.Ports, new PublicIpCache(), TimeProvider.System);

        var running = await probe.CaptureAsync(Ct);
        system.ServiceState = ServiceRunState.Stopped;
        var stopped = await probe.CaptureAsync(Ct);

        Assert.Equal("nHomePc1CNTRL", running.Tailscale.ExitNode?.Id);
        Assert.Equal(EffectiveMode.Tailscale, ModeClassifier.Classify(running).Mode);
        Assert.Null(stopped.Tailscale.Status);
        Assert.True(stopped.IsComplete);
    }

    [Fact]
    public async Task A_failing_probe_is_named_and_classifies_as_unknown()
    {
        var system = new FakeSystem();
        system.FailingOperations.Add("routes.probe");
        var probe = new SystemProbe(system.Ports, new PublicIpCache(), TimeProvider.System);

        var snapshot = await probe.CaptureAsync(Ct);

        Assert.Equal(["routes"], snapshot.ProbeErrors);
        Assert.Equal(EffectiveMode.Unknown, ModeClassifier.Classify(snapshot).Mode);
    }

    [Fact]
    public async Task Attaches_the_cached_public_ip_without_probing_it()
    {
        var system = new FakeSystem();
        var cache = new PublicIpCache();
        var ip = new PublicIpInfo("198.51.100.7", "US", "United States", DateTimeOffset.UnixEpoch, "test");
        cache.Set(ip);
        var probe = new SystemProbe(system.Ports, cache, TimeProvider.System);

        var snapshot = await probe.CaptureAsync(Ct);

        Assert.Same(ip, snapshot.PublicIp);
        Assert.DoesNotContain("ip.probe", system.Calls);
    }

    [Fact]
    public async Task Missing_tailscale_reports_absent_state()
    {
        var system = new FakeSystem { TailscaleInstalled = false };
        var probe = new SystemProbe(system.Ports, new PublicIpCache(), TimeProvider.System);

        var snapshot = await probe.CaptureAsync(Ct);

        Assert.Same(TailscaleState.Absent, snapshot.Tailscale);
    }
}
