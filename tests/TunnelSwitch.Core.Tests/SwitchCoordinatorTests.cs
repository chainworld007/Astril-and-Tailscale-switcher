using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class SwitchCoordinatorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Verified_name_only_selection_is_upgraded_to_a_stable_node_id()
    {
        using var h = new Harness(settings: new AppSettings
        {
            Tailscale = new TailscaleSettings { ExitNode = new ExitNodeSetting { Name = "home-pc" } },
        });
        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);
        Assert.True(result.Succeeded);
        Assert.Equal("nHomePc1CNTRL", h.Settings.Current.Tailscale.ExitNode.Id);
        Assert.Equal("100.101.102.103", h.Settings.Current.Tailscale.ExitNode.Ip);
    }

    [Fact]
    public async Task Incomplete_probe_cannot_trigger_a_blind_switch()
    {
        var system = new FakeSystem().InAstrillMode();
        system.FailingOperations.Add("routes.probe");
        using var h = new Harness(VpnMode.Astrill, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(SwitchOutcome.Rejected, result.Outcome);
        Assert.True(system.AstrillTunnel);
        Assert.DoesNotContain("astrill.toggle", system.Calls);
        Assert.DoesNotContain("svc.start", system.Calls);
        Assert.Equal("Couldn't read: routes", result.Reason);
    }

    [Theory]
    [InlineData(AdapterFixup.Auto)]
    [InlineData(AdapterFixup.Off)]
    public async Task Existing_replacement_adapter_respects_the_guid_fixup_preference(AdapterFixup fixup)
    {
        var system = new FakeSystem { AdapterGuid = Guid.NewGuid() };
        using var h = new Harness(system: system, settings: Harness.WithExitNode with
        {
            Astrill = new AstrillSettings { AdapterFixup = fixup },
        });
        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);
        Assert.True(result.Succeeded);
        Assert.DoesNotContain("adapter.recreate", system.Calls);
        Assert.Equal(fixup == AdapterFixup.Auto ? system.AdapterGuid : null, system.FixedUpGuid);
    }

    [Fact]
    public async Task Stale_direct_preference_does_not_discard_a_working_tunnel_during_rollback()
    {
        var system = new FakeSystem().InAstrillMode();
        system.ExitNodeOnline = false;
        using var h = new Harness(VpnMode.Direct, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, SwitchOrigin.Console, Ct);

        Assert.Equal(SwitchOutcome.ReturnedToPrevious, result.Outcome);
        Assert.Equal(VpnMode.Astrill, result.Final);
        Assert.True(system.AstrillTunnel);
        Assert.Equal(EffectiveMode.Astrill, h.Store.Current.Effective?.Mode);
        Assert.Equal(ServiceStartType.Disabled, system.StartType);
    }

    [Fact]
    public async Task Disabling_ip_checks_clears_the_old_address_and_does_not_contact_a_provider()
    {
        using var h = new Harness(settings: Harness.WithExitNode with
        {
            Switching = new SwitchingSettings { VerifyPublicIp = false },
        });
        h.PublicIp.Set(h.System.PublicIp);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.True(result.Succeeded);
        Assert.False(result.Verified);
        Assert.Null(h.Store.Current.System?.PublicIp);
        Assert.Empty(h.StateFile.Current.LastIpByMode);
        Assert.DoesNotContain("ip.probe", h.System.Calls);
    }

    [Fact]
    public async Task Maintenance_and_switches_cannot_overlap()
    {
        using var h = new Harness();
        using (var lease = h.Coordinator.TryBeginMaintenance())
        {
            Assert.NotNull(lease);
            Assert.Null(h.Coordinator.TryBeginMaintenance());
            Assert.Equal(SwitchOutcome.Busy, (await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct)).Outcome);
            Assert.Empty(h.System.Calls);
        }
        Assert.False(h.Coordinator.IsBusy);
    }

    [Fact]
    public async Task Reapplying_tailscale_updates_the_lan_preference_and_corrects_automatic_start()
    {
        var system = new FakeSystem().InTailscaleMode();
        system.StartType = ServiceStartType.Automatic;
        using var h = new Harness(VpnMode.Tailscale, system: system);
        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);
        Assert.True(result.Succeeded);
        Assert.Equal(ServiceStartType.Manual, system.StartType);
        Assert.Contains("ts.exit-node.100.101.102.103", system.Calls);
        Assert.DoesNotContain("svc.start", system.Calls);
    }

    [Fact]
    public async Task Cancellation_during_the_final_check_still_rolls_back()
    {
        using var h = new Harness();
        h.System.BeforeOperation = op =>
        {
            if (op == "ip.probe") h.Coordinator.Cancel();
            return Task.CompletedTask;
        };
        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);
        Assert.Equal(SwitchOutcome.Cancelled, result.Outcome);
        Assert.Equal(VpnMode.Direct, result.Final);
        Assert.Null(h.System.ExitNodeId);
        Assert.Equal(ServiceStartType.Disabled, h.System.StartType);
    }

    [Fact]
    public async Task Repeated_round_trips_leave_exactly_one_astrill_adapter_and_no_tailscale_exit_node()
    {
        using var h = new Harness(VpnMode.Astrill, system: new FakeSystem().InAstrillMode());
        for (var i = 0; i < 10; i++)
        {
            Assert.True((await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct)).Succeeded);
            Assert.Equal(EgressKind.Tailscale, h.System.Egress);
            Assert.False(h.System.AstrillTunnel);
            Assert.True((await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct)).Succeeded);
            Assert.Equal(EgressKind.Astrill, h.System.Egress);
            Assert.Equal(1, h.System.AdapterCount);
            Assert.Null(h.System.ExitNodeId);
            Assert.Equal(ServiceStartType.Disabled, h.System.StartType);
        }
    }

    [Fact]
    public async Task Tailscale_to_Astrill_stops_Tailscale_restores_adapter_and_connects()
    {
        using var h = new Harness(VpnMode.Tailscale, system: new FakeSystem().InTailscaleMode());

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(new SwitchResult(SwitchOutcome.Succeeded, VpnMode.Astrill, VpnMode.Astrill, true), result);
        Assert.Equal(ServiceRunState.Stopped, h.System.ServiceState);
        Assert.Equal(ServiceStartType.Disabled, h.System.StartType);
        Assert.Null(h.System.ExitNodeId);
        Assert.False(h.System.TrayRunning);
        Assert.True(h.System.AstrillTunnel);
        Assert.Equal(AdapterStatus.Up, h.System.Adapter);
        Assert.Equal(1, h.System.TogglePresses);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), h.System.FixedUpGuid);
        Assert.Equal(new IdleState(VpnMode.Astrill, true), h.Store.Current.State);
        Assert.Equal(VpnMode.Astrill, h.Store.Current.Desired);
        Assert.Equal(VpnMode.Astrill, h.StateFile.Current.DesiredMode);
        Assert.Equal("203.0.113.24", h.StateFile.Current.LastIpByMode[VpnMode.Astrill].Address);
    }

    [Fact]
    public async Task Astrill_to_Tailscale_disconnects_and_closes_Astrill_then_uses_the_exit_node()
    {
        using var h = new Harness(VpnMode.Astrill, system: new FakeSystem().InAstrillMode());

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(new SwitchResult(SwitchOutcome.Succeeded, VpnMode.Tailscale, VpnMode.Tailscale, true), result);
        Assert.False(h.System.AstrillTunnel);
        Assert.False(h.System.AstrillApp);
        Assert.Equal(ServiceRunState.Running, h.System.ServiceState);
        Assert.Equal(ServiceStartType.Manual, h.System.StartType);
        Assert.True(h.System.TrayRunning);
        Assert.Equal("nHomePc1CNTRL", h.System.ExitNodeId);
        Assert.Contains("ts.exit-node.100.101.102.103", h.System.Calls);
        Assert.Equal(VpnMode.Tailscale, h.StateFile.Current.DesiredMode);
    }

    [Fact]
    public async Task Direct_turns_off_both_tunnels()
    {
        using var h = new Harness(VpnMode.Astrill, system: new FakeSystem().InAstrillMode());

        var result = await h.Coordinator.SwitchAsync(VpnMode.Direct, ct: Ct);

        Assert.True(result.Succeeded);
        Assert.False(h.System.AstrillTunnel);
        Assert.Equal(ServiceRunState.Stopped, h.System.ServiceState);
        Assert.Equal(new IdleState(VpnMode.Direct, true), h.Store.Current.State);
    }

    [Fact]
    public async Task Tailscale_without_an_exit_node_is_refused_before_anything_changes()
    {
        using var h = new Harness(VpnMode.Astrill, settings: new AppSettings(), system: new FakeSystem().InAstrillMode());

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(SwitchOutcome.NeedsExitNode, result.Outcome);
        Assert.Equal(VpnMode.Astrill, result.Final);
        Assert.Equal(["svc.query", "astrill.probe", "adapter.probe", "routes.probe"], h.System.Calls);
        Assert.True(h.System.AstrillTunnel);
    }

    [Fact]
    public async Task Astrill_when_not_installed_is_rejected()
    {
        var system = new FakeSystem { AstrillInstalled = false };
        using var h = new Harness(system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(SwitchOutcome.Rejected, result.Outcome);
        Assert.Equal("Astrill isn't installed.", result.Reason);
    }

    [Fact]
    public async Task Stage_one_stop_failure_restores_the_exit_node_already_disconnected()
    {
        var system = new FakeSystem().InTailscaleMode();
        system.FailingOperations.Add("svc.stop");
        using var h = new Harness(VpnMode.Tailscale, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(SwitchOutcome.ReturnedToPrevious, result.Outcome);
        Assert.Equal("Turn off Tailscale", result.FailedStage);
        Assert.Equal(VpnMode.Tailscale, result.Final);
        Assert.DoesNotContain("adapter.recreate", system.Calls);
        Assert.Contains("ts.up", system.Calls);
        Assert.Equal(system.Peers[0].Id, system.ExitNodeId);
        Assert.Equal(EgressKind.Tailscale, system.Egress);
        Assert.Equal(EffectiveMode.Tailscale, h.Store.Current.Effective?.Mode);
        var failed = Assert.IsType<FailedState>(h.Store.Current.State);
        Assert.Equal(VpnMode.Tailscale, failed.ReturnedTo);
        Assert.Equal(VpnMode.Tailscale, h.Store.Current.Desired);
    }

    [Fact]
    public async Task Stage_one_close_failure_reconnects_the_disconnected_astrill_tunnel()
    {
        var system = new FakeSystem().InAstrillMode();
        system.FailingOperations.Add("astrill.exit");
        using var h = new Harness(VpnMode.Astrill, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(SwitchOutcome.ReturnedToPrevious, result.Outcome);
        Assert.Equal(VpnMode.Astrill, result.Final);
        Assert.Equal(2, system.TogglePresses);
        Assert.Equal(EgressKind.Astrill, system.Egress);
        Assert.DoesNotContain("svc.start", system.Calls);
    }

    [Fact]
    public async Task Failed_first_action_leaves_a_working_vpn_untouched()
    {
        var system = new FakeSystem().InAstrillMode();
        system.FailingOperations.Add("astrill.toggle");
        using var h = new Harness(VpnMode.Astrill, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(SwitchOutcome.Failed, result.Outcome);
        Assert.Equal(VpnMode.Astrill, result.Final);
        Assert.Equal(EffectiveMode.Astrill, h.Store.Current.Effective?.Mode);
        Assert.Null(Assert.IsType<FailedState>(h.Store.Current.State).ReturnedTo);
        Assert.DoesNotContain("svc.start", system.Calls);
        Assert.DoesNotContain("dns.flush", system.Calls);
    }

    [Theory]
    [InlineData(true, null, "Unknown")]
    [InlineData(false, VpnMode.Direct, "Direct")]
    public async Task Failed_shutdown_and_recovery_report_only_observed_egress(bool probeFails, VpnMode? expected, string display)
    {
        var system = new FakeSystem().InTailscaleMode();
        system.FailingOperations.UnionWith(["svc.stop", "ts.up"]);
        system.BeforeOperation = op =>
        {
            if (probeFails && op == "ts.up") system.FailingOperations.Add("routes.probe");
            return Task.CompletedTask;
        };
        using var h = new Harness(VpnMode.Tailscale, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(SwitchOutcome.Failed, result.Outcome);
        Assert.False(result.Verified);
        Assert.Equal(expected, result.Final);
        Assert.Equal(display, result.FinalName);
        Assert.Equal(probeFails ? EffectiveMode.Unknown : EffectiveMode.Direct, h.Store.Current.Effective?.Mode);
        Assert.Equal(VpnMode.Tailscale, h.Store.Current.Desired);
        Assert.True(Assert.IsType<FailedState>(h.Store.Current.State).ReturnFailed);
    }

    [Theory]
    [InlineData(VpnMode.Direct)]
    [InlineData(VpnMode.Astrill)]
    public async Task Unmanaged_tray_survives_switching_away_from_tailscale(VpnMode target)
    {
        var system = new FakeSystem().InTailscaleMode();
        var settings = Harness.WithExitNode with { Tailscale = Harness.WithExitNode.Tailscale with { ManageTrayApp = false } };
        using var h = new Harness(VpnMode.Tailscale, settings, system);

        var result = await h.Coordinator.SwitchAsync(target, ct: Ct);

        Assert.True(result.Succeeded);
        Assert.True(system.TrayRunning);
        Assert.DoesNotContain("ts.tray.close", system.Calls);
        Assert.Equal(ServiceRunState.Stopped, system.ServiceState);
        Assert.Equal(ServiceStartType.Disabled, system.StartType);
    }

    [Fact]
    public async Task Offline_exit_node_returns_to_Astrill_and_rebuilds_its_adapter()
    {
        var system = new FakeSystem().InAstrillMode();
        system.ExitNodeOnline = false;
        using var h = new Harness(VpnMode.Astrill, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(SwitchOutcome.ReturnedToPrevious, result.Outcome);
        Assert.Equal(VpnMode.Astrill, result.Final);
        Assert.Equal("Connect to exit node", result.FailedStage);
        Assert.Equal("Exit node home-pc is offline.", result.Reason);
        Assert.Null(system.ExitNodeId);
        Assert.Equal(ServiceRunState.Stopped, system.ServiceState);
        Assert.Equal(ServiceStartType.Disabled, system.StartType);
        Assert.Contains("adapter.recreate", system.Calls);
        Assert.True(system.AstrillTunnel);
        Assert.Equal(new FailedState(VpnMode.Tailscale, "Connect to exit node", "Exit node home-pc is offline.", VpnMode.Astrill, false),
            h.Store.Current.State);
        Assert.Equal(VpnMode.Astrill, h.StateFile.Current.DesiredMode);
    }

    [Fact]
    public async Task When_the_return_also_fails_the_machine_is_left_on_Direct_with_a_warning()
    {
        var system = new FakeSystem().InTailscaleMode();
        system.ToggleWorks = false;
        system.NeedsLogin = true;
        using var h = new Harness(VpnMode.Tailscale, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(SwitchOutcome.Failed, result.Outcome);
        Assert.Equal(VpnMode.Direct, result.Final);
        var failed = Assert.IsType<FailedState>(h.Store.Current.State);
        Assert.Equal(VpnMode.Direct, failed.ReturnedTo);
        Assert.True(failed.ReturnFailed);
        Assert.Equal(ServiceRunState.Stopped, system.ServiceState);
        Assert.Null(system.ExitNodeId);
        Assert.Equal(VpnMode.Direct, h.Store.Current.Desired);
    }

    [Fact]
    public async Task Stay_direct_policy_skips_the_return_and_goes_to_Direct()
    {
        var system = new FakeSystem().InAstrillMode();
        system.ExitNodeOnline = false;
        var settings = Harness.WithExitNode with { Switching = new SwitchingSettings { OnFailure = FailurePolicy.StayDirect } };
        using var h = new Harness(VpnMode.Astrill, settings, system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(VpnMode.Direct, result.Final);
        Assert.DoesNotContain("adapter.recreate", system.Calls);
        var failed = Assert.IsType<FailedState>(h.Store.Current.State);
        Assert.Equal(VpnMode.Direct, failed.ReturnedTo);
        Assert.False(failed.ReturnFailed);
    }

    [Fact]
    public async Task Failed_repair_reports_direct_traffic_but_keeps_the_astrill_preference()
    {
        var system = new FakeSystem { ToggleWorks = false };
        using var h = new Harness(VpnMode.Astrill, system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, SwitchOrigin.Repair, Ct);

        Assert.Equal(SwitchOutcome.Failed, result.Outcome);
        Assert.Equal(VpnMode.Direct, result.Final);
        Assert.Equal(EffectiveMode.Direct, h.Store.Current.Effective?.Mode);
        Assert.Equal("Connect Astrill", result.FailedStage);
        Assert.Equal(VpnMode.Astrill, h.Store.Current.Desired);
    }

    [Fact]
    public async Task Unreachable_public_ip_service_keeps_the_new_mode_as_not_verified()
    {
        var system = new FakeSystem { PublicIp = null };
        using var h = new Harness(system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(new SwitchResult(SwitchOutcome.Succeeded, VpnMode.Astrill, VpnMode.Astrill, false), result);
        Assert.Equal(new IdleState(VpnMode.Astrill, false), h.Store.Current.State);
        Assert.Empty(h.StateFile.Current.LastIpByMode);
    }

    [Fact]
    public async Task Failed_dns_check_is_a_hard_failure_that_returns()
    {
        var system = new FakeSystem { DnsWorks = false };
        using var h = new Harness(system: system);

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(SwitchOutcome.ReturnedToPrevious, result.Outcome);
        Assert.Equal("Verify", result.FailedStage);
        Assert.Equal(VpnMode.Direct, result.Final);
        Assert.False(system.AstrillTunnel);
    }

    [Fact]
    public async Task Cancel_finishes_the_current_step_then_returns_to_the_previous_mode()
    {
        var system = new FakeSystem();
        using var h = new Harness(system: system);
        system.BeforeOperation = op =>
        {
            if (op == "astrill.toggle" && system.TogglePresses == 0)
            {
                h.Coordinator.Cancel();
            }

            return Task.CompletedTask;
        };

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(SwitchOutcome.Cancelled, result.Outcome);
        Assert.Equal(VpnMode.Direct, result.Final);
        Assert.False(system.AstrillTunnel);
        Assert.Equal(2, system.TogglePresses);
        Assert.Equal(new IdleState(VpnMode.Direct, true), h.Store.Current.State);
    }

    [Fact]
    public async Task Cancel_to_Direct_ignores_the_previous_mode()
    {
        var system = new FakeSystem().InAstrillMode();
        using var h = new Harness(VpnMode.Astrill, system: system);
        system.BeforeOperation = op =>
        {
            if (op == "ts.tray.start")
            {
                h.Coordinator.Cancel(toDirect: true);
            }

            return Task.CompletedTask;
        };

        var result = await h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);

        Assert.Equal(SwitchOutcome.Cancelled, result.Outcome);
        Assert.Equal(VpnMode.Direct, result.Final);
        Assert.Equal(ServiceRunState.Stopped, system.ServiceState);
        Assert.DoesNotContain("adapter.recreate", system.Calls);
    }

    [Fact]
    public async Task Shutdown_waits_for_an_atomic_step_and_rollback_then_refuses_new_work()
    {
        var system = new FakeSystem().InAstrillMode();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rollingBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recover = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        system.BeforeOperation = op =>
        {
            if (op == "svc.start") { entered.TrySetResult(); return release.Task; }
            if (op == "adapter.recreate") { rollingBack.TrySetResult(); return recover.Task; }
            return Task.CompletedTask;
        };
        using var h = new Harness(VpnMode.Astrill, system: system, timings: SwitchTimings.Default);
        var switching = h.Coordinator.SwitchAsync(VpnMode.Tailscale, ct: Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var shutdown = h.Coordinator.ShutdownAsync(Timeout.InfiniteTimeSpan);
        Assert.False(shutdown.IsCompleted);
        release.SetResult();
        await rollingBack.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(shutdown.IsCompleted);
        recover.SetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(SwitchOutcome.Cancelled, (await switching).Outcome);
        Assert.Equal(EgressKind.Astrill, system.Egress);
        Assert.Equal(new IdleState(VpnMode.Astrill, true), h.Store.Current.State);
        Assert.Null(h.Coordinator.TryBeginMaintenance());
        Assert.Equal(SwitchOutcome.Rejected, (await h.Coordinator.SwitchAsync(VpnMode.Direct, ct: Ct)).Outcome);
        Assert.Equal(EgressKind.Astrill, system.Egress);
    }

    [Fact]
    public async Task A_second_switch_while_one_runs_is_refused_as_busy()
    {
        var system = new FakeSystem();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        system.BeforeOperation = op =>
        {
            if (op != "astrill.launch")
            {
                return Task.CompletedTask;
            }

            entered.TrySetResult();
            return release.Task;
        };
        using var h = new Harness(system: system, timings: new SwitchTimings { PollInterval = TimeSpan.FromMilliseconds(1) });

        var first = h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var second = await h.Coordinator.SwitchAsync(VpnMode.Direct, ct: Ct);
        Assert.Equal(SwitchOutcome.Busy, second.Outcome);
        Assert.True(h.Coordinator.IsBusy);

        release.SetResult();
        await first;
    }

    [Fact]
    public async Task Switching_state_reports_each_stage_with_its_progress()
    {
        using var h = new Harness();
        var seen = new List<SwitchingState>();
        h.Store.Changed += (_, s) =>
        {
            if (s.State is SwitchingState switching)
            {
                lock (seen) seen.Add(switching);
            }
        };

        await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        var last = seen[^1];
        Assert.Equal(["Turn off Tailscale", "Prepare Astrill adapter", "Connect Astrill", "Verify"], last.Stages.Select(s => s.Title));
        Assert.All(last.Stages, s => Assert.Equal(StageStatus.Done, s.Status));
        Assert.Contains(seen, s => s.Stages[2].Status == StageStatus.Running && s.Stages[2].Detail == "Connect Astrill");
        Assert.True(last.CanCancel);
    }

    [Fact]
    public async Task Completed_event_carries_the_result()
    {
        using var h = new Harness();
        SwitchResult? completed = null;
        h.Coordinator.Completed += (_, r) => completed = r;

        var result = await h.Coordinator.SwitchAsync(VpnMode.Astrill, ct: Ct);

        Assert.Equal(result, completed);
    }
}
