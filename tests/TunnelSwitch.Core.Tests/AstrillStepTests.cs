using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class AstrillStepTests
{
    private static readonly SwitchTimings Fast = new() { PollInterval = TimeSpan.FromMilliseconds(1), Scale = 0.002 };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Tunnel_that_appears_between_check_and_apply_is_not_toggled_off()
    {
        var system = new FakeSystem { AstrillApp = true };
        var step = new AstrillConnectStep(system.Ports.Astrill, system.Ports.Adapter, system.Ports.Routes, Fast);
        Assert.False(await step.IsSatisfiedAsync(Ct));
        system.InAstrillMode();
        await step.ApplyAsync(Ct);
        Assert.Equal(0, system.TogglePresses);
        Assert.True((await step.VerifyAsync(Ct)).Ok);
    }

    [Fact]
    public async Task Connect_never_presses_while_a_tunnel_process_already_exists()
    {
        var system = new FakeSystem { AstrillApp = true, AstrillTunnel = true };
        var step = new AstrillConnectStep(system.Ports.Astrill, system.Ports.Adapter, system.Ports.Routes, Fast);

        var satisfied = await step.IsSatisfiedAsync(Ct);

        Assert.True(satisfied);
        Assert.Equal(0, system.TogglePresses);
    }

    [Fact]
    public async Task Connect_presses_once_when_the_tunnel_appears()
    {
        var system = new FakeSystem { AstrillApp = true };
        var step = new AstrillConnectStep(system.Ports.Astrill, system.Ports.Adapter, system.Ports.Routes, Fast);

        await step.ApplyAsync(Ct);

        Assert.Equal(1, system.TogglePresses);
        Assert.True((await step.VerifyAsync(Ct)).Ok);
    }

    [Fact]
    public async Task Connect_retries_exactly_once_when_nothing_happens()
    {
        var system = new FakeSystem { AstrillApp = true, ToggleWorks = false };
        var step = new AstrillConnectStep(system.Ports.Astrill, system.Ports.Adapter, system.Ports.Routes, Fast);

        await step.ApplyAsync(Ct);

        Assert.Equal(2, system.TogglePresses);
        Assert.Equal(new StepCheck(false, "Astrill's tunnel process hasn't started."), await step.VerifyAsync(Ct));
    }

    [Fact]
    public async Task Disconnect_restarts_the_helper_when_the_toggle_is_ignored()
    {
        var system = new FakeSystem().InAstrillMode();
        system.ToggleWorks = false;
        var step = new AstrillDisconnectStep(system.Ports.Astrill, system.Ports.Routes, Fast);

        await step.ApplyAsync(Ct);

        Assert.Equal(1, system.TogglePresses);
        Assert.Contains("astrill.restart-helper", system.Calls);
        Assert.True((await step.VerifyAsync(Ct)).Ok);
    }

    [Fact]
    public async Task Disconnect_with_the_app_gone_does_not_press_and_restarts_the_helper()
    {
        var system = new FakeSystem().InAstrillMode();
        system.AstrillApp = false;
        var step = new AstrillDisconnectStep(system.Ports.Astrill, system.Ports.Routes, Fast);

        await step.ApplyAsync(Ct);

        Assert.Equal(0, system.TogglePresses);
        Assert.Contains("astrill.restart-helper", system.Calls);
    }

    [Fact]
    public async Task Disconnect_is_satisfied_when_no_tunnel_and_no_astrill_route()
    {
        var system = new FakeSystem { AstrillApp = true };
        var step = new AstrillDisconnectStep(system.Ports.Astrill, system.Ports.Routes, Fast);

        Assert.True(await step.IsSatisfiedAsync(Ct));
        Assert.Equal(0, system.TogglePresses);
    }
}
