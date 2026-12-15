using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Monitoring;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Core.Tests.Fakes;

namespace TunnelSwitch.Core.Tests;

public class StartupReconcilerTests
{
    private static readonly ReconcilerTimings Fast = new()
    {
        NetworkWait = TimeSpan.FromMilliseconds(30),
        NetworkPoll = TimeSpan.FromMilliseconds(2),
        CountdownSeconds = 5,
        CountdownTick = TimeSpan.FromMilliseconds(2),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Offline_restore_responds_immediately_to_user_choice(bool stayDirect)
    {
        using var h = new Harness(VpnMode.Astrill, system: new FakeSystem { PhysicalRoute = false });
        var reconciler = Create(h, new FakeNetwork());
        h.Store.Changed += (_, current) =>
        {
            if (current.State is not WaitingForNetworkState) return;
            if (stayDirect) reconciler.StayDirect();
            else reconciler.Abort();
        };

        var result = await reconciler.RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

        if (stayDirect) Assert.Equal(VpnMode.Direct, result?.Final);
        else Assert.Null(result);
        Assert.DoesNotContain("astrill.launch", h.System.Calls);
    }

    private static StartupReconciler Create(Harness h, FakeNetwork network) => new(
        new SystemProbe(h.System.Ports, h.PublicIp, TimeProvider.System),
        h.Coordinator, h.Store, h.Settings, h.StateFile, network, TimeProvider.System, Fast);

    private sealed class UnavailableProbe : ISystemProbe
    {
        public Task<SystemSnapshot> CaptureAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Connection data unavailable");
    }

    [Fact]
    public async Task First_start_waits_for_a_choice_when_the_probe_throws()
    {
        using var h = new Harness();
        h.StateFile.Update(_ => new PersistedState());
        var reconciler = new StartupReconciler(new UnavailableProbe(), h.Coordinator, h.Store, h.Settings,
            h.StateFile, new FakeNetwork(), TimeProvider.System, Fast);

        var result = await reconciler.RunAsync(Ct);

        Assert.Null(result);
        Assert.IsType<AwaitingModeChoiceState>(h.Store.Current.State);
        Assert.Null(h.StateFile.Current.ModeSince);
        Assert.Empty(h.System.Calls);
    }

    [Fact]
    public async Task First_start_adopts_the_running_mode_instead_of_switching_away_from_it()
    {
        using var h = new Harness(VpnMode.Direct, system: new FakeSystem().InAstrillMode());
        h.StateFile.Update(_ => new PersistedState());

        var result = await Create(h, new FakeNetwork()).RunAsync(Ct);

        Assert.Null(result);
        Assert.Equal(0, h.System.TogglePresses);
        Assert.True(h.System.AstrillTunnel);
        Assert.Equal(VpnMode.Astrill, h.StateFile.Current.DesiredMode);
        Assert.NotNull(h.StateFile.Current.ModeSince);
        Assert.Equal(VpnMode.Astrill, h.Store.Current.Desired);
    }

    [Fact]
    public async Task First_start_does_not_disconnect_on_ambiguous_incomplete_or_offline_detection()
    {
        var incomplete = new FakeSystem().InAstrillMode();
        incomplete.FailingOperations.Add("adapter.probe");
        var mixed = new FakeSystem().InAstrillMode();
        mixed.EgressOverride = EgressKind.Split;
        foreach (var system in new[] { incomplete, mixed, new FakeSystem { PhysicalRoute = false } })
        {
            using var h = new Harness(system: system);
            h.StateFile.Update(_ => new PersistedState());
            var states = new List<AppState>();
            h.Store.Changed += (_, value) => states.Add(value.State);

            var result = await Create(h, new FakeNetwork()).RunAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

            Assert.Null(result);
            Assert.IsType<AwaitingModeChoiceState>(h.Store.Current.State);
            Assert.DoesNotContain(states, state => state is CountdownState or SwitchingState);
            Assert.Null(h.StateFile.Current.ModeSince);
            Assert.Null(h.StateFile.Current.LastSwitch);
            Assert.All(system.Calls, op => Assert.Contains(op, new[] { "svc.query", "routes.probe", "astrill.probe", "adapter.probe" }));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Tailscale_restore_only_skips_the_selected_online_exit_node(bool matches)
    {
        var system = new FakeSystem().InTailscaleMode();
        if (!matches)
        {
            system.Peers[1] = system.Peers[1] with { ExitNodeOption = true, Online = true };
            system.ExitNodeId = system.Peers[1].Id;
        }
        using var h = new Harness(VpnMode.Tailscale, system: system);

        var result = await Create(h, new FakeNetwork()).RunAsync(Ct);

        if (matches) Assert.Null(result);
        else Assert.Equal(SwitchOutcome.Succeeded, result?.Outcome);
        Assert.Equal(system.Peers[0].Id, system.ExitNodeId);
        Assert.Equal(matches ? 0 : 1, system.Calls.Count(op => op.StartsWith("ts.exit-node.")));
    }

    [Fact]
    public async Task Offline_exit_node_with_tunnel_routes_does_not_skip_restore()
    {
        var system = new FakeSystem().InTailscaleMode();
        system.ExitNodeOnline = false;
        system.EgressOverride = EgressKind.Tailscale;
        system.BeforeOperation = op =>
        {
            if (op == "ts.exit-node.100.101.102.103") system.ExitNodeOnline = true;
            return Task.CompletedTask;
        };
        using var h = new Harness(VpnMode.Tailscale, system: system);

        var result = await Create(h, new FakeNetwork()).RunAsync(Ct);

        Assert.Equal(SwitchOutcome.Succeeded, result?.Outcome);
        Assert.True(system.ExitNodeOnline);
    }

    [Fact]
    public async Task Restores_the_last_mode_after_the_countdown()
    {
        using var h = new Harness(VpnMode.Astrill);
        var countdown = new List<int>();
        h.Store.Changed += (_, s) => { if (s.State is CountdownState c) countdown.Add(c.SecondsLeft); };

        var result = await Create(h, new FakeNetwork()).RunAsync(Ct);

        Assert.Equal(SwitchOutcome.Succeeded, result?.Outcome);
        Assert.Equal(VpnMode.Astrill, result?.Final);
        Assert.Equal([5, 4, 3, 2, 1], countdown);
        Assert.True(h.System.AstrillTunnel);
    }

    [Fact]
    public async Task Does_nothing_when_already_on_the_chosen_mode()
    {
        using var h = new Harness(VpnMode.Astrill, system: new FakeSystem().InAstrillMode());

        var result = await Create(h, new FakeNetwork()).RunAsync(Ct);

        Assert.Null(result);
        Assert.Equal(0, h.System.TogglePresses);
        Assert.Equal(new IdleState(VpnMode.Astrill, false), h.Store.Current.State);
    }

    [Fact]
    public async Task Stay_direct_during_the_countdown_switches_to_Direct_instead()
    {
        using var h = new Harness(VpnMode.Astrill, system: new FakeSystem().InTailscaleMode());
        var reconciler = Create(h, new FakeNetwork());
        h.Store.Changed += (_, s) => { if (s.State is CountdownState { SecondsLeft: 4 }) reconciler.StayDirect(); };

        var result = await reconciler.RunAsync(Ct);

        Assert.Equal(VpnMode.Direct, result?.Final);
        Assert.False(h.System.AstrillTunnel);
        Assert.Equal(ServiceRunState.Stopped, h.System.ServiceState);
    }

    [Fact]
    public async Task Abort_during_the_countdown_drops_the_restore()
    {
        using var h = new Harness(VpnMode.Astrill);
        var reconciler = Create(h, new FakeNetwork());
        h.Store.Changed += (_, s) => { if (s.State is CountdownState { SecondsLeft: 3 }) reconciler.Abort(); };

        var result = await reconciler.RunAsync(Ct);

        Assert.Null(result);
        Assert.False(h.System.AstrillTunnel);
        Assert.DoesNotContain("astrill.launch", h.System.Calls);
    }

    [Fact]
    public async Task Waits_quietly_for_a_network_then_restores()
    {
        var system = new FakeSystem { PhysicalRoute = false };
        using var h = new Harness(VpnMode.Astrill, system: system);
        var network = new FakeNetwork();
        var sawWaiting = new TaskCompletionSource();
        h.Store.Changed += (_, s) =>
        {
            if (s.State is WaitingForNetworkState { Desired: VpnMode.Astrill })
            {
                sawWaiting.TrySetResult();
            }
        };

        var run = Create(h, network).RunAsync(Ct);
        await sawWaiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        system.PhysicalRoute = true;
        network.Raise();
        var result = await run;

        Assert.Equal(VpnMode.Astrill, result?.Final);
    }

    [Fact]
    public async Task Restore_mode_setting_overrides_the_last_mode()
    {
        using var h = new Harness(VpnMode.Astrill,
            settings: Harness.WithExitNode with { Startup = new StartupSettings { RestoreMode = RestoreMode.Direct } },
            system: new FakeSystem().InAstrillMode());

        var result = await Create(h, new FakeNetwork()).RunAsync(Ct);

        Assert.Equal(VpnMode.Direct, result?.Final);
    }

    private sealed class FakeNetwork : INetworkEvents
    {
        public event EventHandler? NetworkChanged;

        public void Raise() => NetworkChanged?.Invoke(this, EventArgs.Empty);
    }
}
