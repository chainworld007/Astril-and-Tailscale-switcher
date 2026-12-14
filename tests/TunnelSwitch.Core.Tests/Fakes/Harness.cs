using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.Core.Tests.Fakes;

internal sealed class Harness : IDisposable
{
    public static readonly AppSettings WithExitNode = new()
    {
        Tailscale = new TailscaleSettings { ExitNode = new ExitNodeSetting { Id = "nHomePc1CNTRL", Name = "home-pc" } },
    };

    public Harness(VpnMode desired = VpnMode.Direct, AppSettings? settings = null, FakeSystem? system = null, SwitchTimings? timings = null)
    {
        Timings = timings ?? new SwitchTimings { PollInterval = TimeSpan.FromMilliseconds(1), Scale = 0.002 };
        System = system ?? new FakeSystem();
        Store = new StateStore(desired);
        Settings = new SettingsStore(null);
        Settings.Save(settings ?? WithExitNode);
        StateFile = new StateFile(null);
        StateFile.Update(s => s with { DesiredMode = desired, ModeSince = DateTimeOffset.UnixEpoch });
        Plans = new PlanBuilder(System.Ports, Timings);
        Coordinator = new SwitchCoordinator(Plans, System.Ports, Store, Settings, StateFile, PublicIp, TimeProvider.System, Timings);
    }

    public SwitchTimings Timings { get; }

    public FakeSystem System { get; }

    public StateStore Store { get; }

    public SettingsStore Settings { get; }

    public StateFile StateFile { get; }

    public PublicIpCache PublicIp { get; } = new();

    public PlanBuilder Plans { get; }

    public SwitchCoordinator Coordinator { get; }

    public void Dispose() => Coordinator.Dispose();
}

internal static class Snapshots
{
    public static SystemSnapshot Make(
        TunnelPhase astrill = TunnelPhase.Disconnected,
        ServiceRunState service = ServiceRunState.Stopped,
        bool exitNode = false,
        bool exitNodeOnline = true,
        TailscaleBackend backend = TailscaleBackend.Running,
        EgressKind egress = EgressKind.Physical,
        bool physicalRoute = true,
        ServiceStartType startType = ServiceStartType.Disabled,
        bool shortcut = false,
        string[]? errors = null)
    {
        var running = service is ServiceRunState.Running or ServiceRunState.StartPending;
        var status = running
            ? new TailscaleStatus(backend, null, [],
                exitNode ? new ExitNodeStatus("nHomePc1CNTRL", exitNodeOnline, ["100.101.102.103"]) : null, [])
            : null;

        return new SystemSnapshot(
            DateTimeOffset.UnixEpoch,
            new TailscaleState(true, service, startType, shortcut, running, status),
            new AstrillState(true, astrill != TunnelPhase.Disconnected, AstrillProtocol.WireGuard, astrill,
                astrill == TunnelPhase.Connected ? AdapterStatus.Up : AdapterStatus.Down, FakeSystem.RegisteredGuid, 1, null),
            new RouteState(egress, physicalRoute, egress.ToString(), []),
            null,
            errors ?? []);
    }
}
