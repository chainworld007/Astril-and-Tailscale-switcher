using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class PlanBuilderTests
{
    private static readonly PlanBuilder Builder = new(new FakeSystem().Ports, SwitchTimings.Default);

    [Fact]
    public void Astrill_plan_has_the_four_stages_from_the_design()
    {
        var plan = Builder.Build(VpnMode.Astrill, new AppSettings());

        Assert.Equal(["Turn off Tailscale", "Prepare Astrill adapter", "Connect Astrill", "Verify"], plan.Stages.Select(s => s.Title));
        Assert.Equal(
            ["Clear exit node", "Disconnect Tailscale", "Close Tailscale app", "Stop Tailscale service", "Keep Tailscale from starting"],
            plan.Stages[0].Steps.Select(s => s.Title));
        Assert.Equal(["Start Astrill", "Connect Astrill"], plan.Stages[2].Steps.Select(s => s.Title));
        Assert.Equal(["Flush DNS cache", "Check routes", "Resolve a test name", "Check public IP"], plan.Stages[3].Steps.Select(s => s.Title));
    }

    [Fact]
    public void Tailscale_plan_has_the_four_stages_and_names_the_exit_node()
    {
        var plan = Builder.Build(VpnMode.Tailscale, Harness.WithExitNode);

        Assert.Equal(["Turn off Astrill", "Start Tailscale", "Connect to exit node", "Verify"], plan.Stages.Select(s => s.Title));
        Assert.Equal(["Disconnect Astrill", "Close Astrill"], plan.Stages[0].Steps.Select(s => s.Title));
        Assert.Equal(
            ["Allow Tailscale service to start", "Start Tailscale service", "Start Tailscale app", "Wait for Tailscale"],
            plan.Stages[1].Steps.Select(s => s.Title));
        Assert.Equal(["Bring Tailscale up", "Use exit node home-pc", "Wait for exit node"], plan.Stages[2].Steps.Select(s => s.Title));
    }

    [Fact]
    public void Direct_plan_runs_stage_one_of_both_plans_then_verifies_without_a_dns_test()
    {
        var plan = Builder.Build(VpnMode.Direct, new AppSettings());

        Assert.Equal(["Turn off Tailscale", "Turn off Astrill", "Verify"], plan.Stages.Select(s => s.Title));
        Assert.DoesNotContain(plan.Stages[2].Steps, s => s.Title == "Resolve a test name");
    }

    [Fact]
    public void Settings_remove_optional_steps()
    {
        var settings = Harness.WithExitNode with
        {
            Astrill = new AstrillSettings { CloseAppInTailscaleMode = false },
            Tailscale = Harness.WithExitNode.Tailscale with { ManageTrayApp = false },
            Switching = new SwitchingSettings { VerifyPublicIp = false },
        };

        var plan = Builder.Build(VpnMode.Tailscale, settings);

        Assert.Equal(["Disconnect Astrill"], plan.Stages[0].Steps.Select(s => s.Title));
        Assert.DoesNotContain(plan.Stages[1].Steps, s => s.Title == "Start Tailscale app");
        Assert.DoesNotContain(plan.Stages[3].Steps, s => s.Title == "Check public IP");
        foreach (var target in new[] { VpnMode.Direct, VpnMode.Astrill })
        {
            var shutdown = Builder.Build(target, settings).Stages[0];
            Assert.Equal(["Clear exit node", "Disconnect Tailscale", "Stop Tailscale service", "Keep Tailscale from starting"],
                shutdown.Steps.Select(s => s.Title));
        }
    }

    [Fact]
    public void Only_the_public_ip_check_is_soft_and_tailscale_cleanup_before_the_service_stop_is_best_effort()
    {
        var plan = Builder.Build(VpnMode.Astrill, new AppSettings());
        var steps = plan.Stages.SelectMany(s => s.Steps).ToArray();

        Assert.Equal(["Check public IP"], steps.Where(s => s.Severity == StepSeverity.Soft).Select(s => s.Title));
        Assert.Equal(
            ["Clear exit node", "Disconnect Tailscale", "Close Tailscale app"],
            steps.Where(s => s.Severity == StepSeverity.BestEffort).Select(s => s.Title));
    }

    [Theory]
    [InlineData("Clear exit node", 10)]
    [InlineData("Disconnect Tailscale", 5)]
    [InlineData("Stop Tailscale service", 30)]
    [InlineData("Restore Astrill adapter", 60)]
    [InlineData("Start Astrill", 20)]
    [InlineData("Connect Astrill", 45)]
    public void Astrill_plan_uses_the_design_timeouts(string step, int seconds)
    {
        var plan = Builder.Build(VpnMode.Astrill, new AppSettings());

        var match = plan.Stages.SelectMany(s => s.Steps).Single(s => s.Title == step);

        Assert.Equal(TimeSpan.FromSeconds(seconds), match.Timeout);
    }
}
