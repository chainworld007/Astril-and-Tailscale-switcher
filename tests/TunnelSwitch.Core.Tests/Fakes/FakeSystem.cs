using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;

namespace TunnelSwitch.Core.Tests.Fakes;

/// <summary>
/// An in-memory laptop. Starting the Tailscale service deletes Astrill's adapter, as the real
/// wintun.dll does, so plans have to recover it the same way they will on hardware.
/// </summary>
internal sealed class FakeSystem
{
    public static readonly Guid RegisteredGuid = Guid.Parse("a6faee36-3f6e-4b2a-9e08-750de4de0f26");

    private readonly object _gate = new();

    public FakeSystem()
    {
        Ports = new SwitchPorts(
            new FakeTailscaleService(this),
            new FakeTailscaleClient(this),
            new FakeAstrill(this),
            new FakeAdapter(this),
            new FakeRoutes(this),
            new FakeDns(this),
            new FakePublicIp(this));
    }

    public SwitchPorts Ports { get; }

    public List<string> Calls { get; } = [];

    public HashSet<string> FailingOperations { get; } = [];

    public bool TailscaleInstalled { get; set; } = true;
    public ServiceRunState ServiceState { get; set; } = ServiceRunState.Stopped;
    public ServiceStartType StartType { get; set; } = ServiceStartType.Disabled;
    public bool StartupShortcut { get; set; }
    public bool TrayRunning { get; set; }
    public TailscaleBackend Backend { get; set; } = TailscaleBackend.Stopped;
    public bool NeedsLogin { get; set; }
    public string? ExitNodeId { get; set; }
    public bool ExitNodeOnline { get; set; } = true;

    public List<TailscalePeer> Peers { get; } =
    [
        new("nHomePc1CNTRL", "HOME-PC", "home-pc.tail1234.ts.net.", ["100.101.102.103", "fd7a:115c:a1e0::1"], true, true, false, "windows"),
        new("nPhone2CNTRL", "pixel", "pixel.tail1234.ts.net.", ["100.88.1.2"], true, false, false, "android"),
    ];

    public bool AstrillInstalled { get; set; } = true;
    public bool AstrillApp { get; set; }
    public bool AstrillTunnel { get; set; }
    public AdapterStatus Adapter { get; set; } = AdapterStatus.Down;
    public int AdapterCount { get; set; } = 1;
    public Guid? AdapterGuid { get; set; } = RegisteredGuid;
    public Guid? FixedUpGuid { get; private set; }
    public bool ToggleWorks { get; set; } = true;
    public int TogglePresses { get; private set; }

    public bool PhysicalRoute { get; set; } = true;
    public EgressKind? EgressOverride { get; set; }
    public bool DnsWorks { get; set; } = true;
    public PublicIpInfo? PublicIp { get; set; } =
        new("203.0.113.24", "JP", "Japan", DateTimeOffset.UnixEpoch, "test");

    public Func<string, Task>? BeforeOperation { get; set; }

    public EgressKind Egress
    {
        get
        {
            if (EgressOverride is { } forced) return forced;
            if (AstrillTunnel && Adapter == AdapterStatus.Up) return EgressKind.Astrill;
            if (ServiceState == ServiceRunState.Running && Backend == TailscaleBackend.Running && ExitNodeId is not null && ExitNodeOnline)
                return EgressKind.Tailscale;
            return PhysicalRoute ? EgressKind.Physical : EgressKind.None;
        }
    }

    public FakeSystem InAstrillMode()
    {
        AstrillApp = true;
        AstrillTunnel = true;
        Adapter = AdapterStatus.Up;
        return this;
    }

    public FakeSystem InTailscaleMode()
    {
        ServiceState = ServiceRunState.Running;
        StartType = ServiceStartType.Manual;
        TrayRunning = true;
        Backend = TailscaleBackend.Running;
        ExitNodeId = Peers[0].Id;
        Adapter = AdapterStatus.Missing;
        AdapterCount = 0;
        AdapterGuid = null;
        return this;
    }

    public async Task Op(string name)
    {
        lock (_gate)
        {
            Calls.Add(name);
        }

        if (BeforeOperation is { } hook)
        {
            await hook(name);
        }

        if (FailingOperations.Contains(name))
        {
            throw new InvalidOperationException($"{name} failed (injected)");
        }
    }

    public void PressToggle()
    {
        TogglePresses++;
        if (!ToggleWorks || !AstrillApp)
        {
            return;
        }

        if (AstrillTunnel)
        {
            AstrillTunnel = false;
            if (Adapter == AdapterStatus.Up) Adapter = AdapterStatus.Down;
        }
        else if (Adapter != AdapterStatus.Missing)
        {
            AstrillTunnel = true;
            Adapter = AdapterStatus.Up;
        }
    }

    public TailscaleStatus Status() => new(
        Backend,
        new TailscalePeer("nSelf", "LAPTOP", "laptop.tail1234.ts.net.", ["100.64.0.5"], true, false, false, "windows"),
        Peers.Select(p => p with { IsActiveExitNode = p.Id == ExitNodeId }).ToArray(),
        ExitNodeId is null ? null : new ExitNodeStatus(ExitNodeId, ExitNodeOnline, [Peers.First(p => p.Id == ExitNodeId).TailscaleIps[0]]),
        []);

    public void FixUpGuid(Guid guid) => FixedUpGuid = guid;

    private sealed class FakeTailscaleService(FakeSystem s) : ITailscaleService
    {
        public async Task<TailscaleServiceInfo> QueryAsync(CancellationToken ct)
        {
            await s.Op("svc.query");
            return s.TailscaleInstalled
                ? new TailscaleServiceInfo(true, s.ServiceState, s.StartType, s.StartupShortcut)
                : new TailscaleServiceInfo(false, ServiceRunState.NotInstalled, ServiceStartType.Unknown, false);
        }

        public async Task SetStartTypeAsync(ServiceStartType startType, CancellationToken ct)
        {
            await s.Op($"svc.starttype.{startType}");
            s.StartType = startType;
        }

        public async Task StartAsync(CancellationToken ct)
        {
            await s.Op("svc.start");
            if (s.StartType == ServiceStartType.Disabled)
            {
                throw new InvalidOperationException("The service is disabled.");
            }

            s.ServiceState = ServiceRunState.Running;
            s.Backend = s.NeedsLogin ? TailscaleBackend.NeedsLogin : TailscaleBackend.Stopped;
            s.Adapter = AdapterStatus.Missing;
            s.AdapterCount = 0;
            s.AdapterGuid = null;
            s.AstrillTunnel = false;
        }

        public async Task StopAsync(CancellationToken ct)
        {
            await s.Op("svc.stop");
            s.ServiceState = ServiceRunState.Stopped;
        }

        public async Task SuppressStartupShortcutAsync(CancellationToken ct)
        {
            await s.Op("svc.suppress-shortcut");
            s.StartupShortcut = false;
        }

        public async Task RestoreStartupShortcutAsync(CancellationToken ct) => await s.Op("svc.restore-shortcut");
    }

    private sealed class FakeTailscaleClient(FakeSystem s) : ITailscaleClient
    {
        public bool IsInstalled => s.TailscaleInstalled;

        public async Task<TailscaleStatus> GetStatusAsync(CancellationToken ct)
        {
            await s.Op("ts.status");
            if (s.ServiceState != ServiceRunState.Running)
            {
                throw new InvalidOperationException("tailscaled is not running");
            }

            return s.Status();
        }

        public async Task UpAsync(CancellationToken ct)
        {
            await s.Op("ts.up");
            s.Backend = s.NeedsLogin ? TailscaleBackend.NeedsLogin : TailscaleBackend.Running;
        }

        public async Task DownAsync(CancellationToken ct)
        {
            await s.Op("ts.down");
            s.Backend = TailscaleBackend.Stopped;
        }

        public async Task SetExitNodeAsync(string? ip, bool allowLanAccess, CancellationToken ct)
        {
            await s.Op(ip is null ? "ts.exit-node.clear" : $"ts.exit-node.{ip}");
            s.ExitNodeId = ip is null ? null : s.Peers.First(p => p.TailscaleIps.Contains(ip)).Id;
        }

        public bool IsTrayAppRunning() => s.TrayRunning;

        public async Task StartTrayAppAsync(CancellationToken ct)
        {
            await s.Op("ts.tray.start");
            s.TrayRunning = true;
        }

        public async Task CloseTrayAppAsync(CancellationToken ct)
        {
            await s.Op("ts.tray.close");
            s.TrayRunning = false;
        }
    }

    private sealed class FakeAstrill(FakeSystem s) : IAstrillController
    {
        public async Task<AstrillProcessInfo> ProbeAsync(CancellationToken ct)
        {
            await s.Op("astrill.probe");
            return new AstrillProcessInfo(s.AstrillInstalled, s.AstrillApp, s.AstrillTunnel, AstrillProtocol.WireGuard,
                s.AstrillTunnel ? DateTimeOffset.UnixEpoch : null);
        }

        public async Task LaunchAsync(CancellationToken ct)
        {
            await s.Op("astrill.launch");
            s.AstrillApp = true;
        }

        public async Task ExitAsync(CancellationToken ct)
        {
            await s.Op("astrill.exit");
            s.AstrillApp = false;
            s.AstrillTunnel = false;
            if (s.Adapter == AdapterStatus.Up) s.Adapter = AdapterStatus.Down;
        }

        public async Task PressToggleAsync(CancellationToken ct)
        {
            await s.Op("astrill.toggle");
            s.PressToggle();
        }

        public async Task RestartHelperServiceAsync(CancellationToken ct)
        {
            await s.Op("astrill.restart-helper");
            s.AstrillTunnel = false;
            if (s.Adapter == AdapterStatus.Up) s.Adapter = AdapterStatus.Down;
        }
    }

    private sealed class FakeAdapter(FakeSystem s) : IAstrillAdapter
    {
        public async Task<AdapterInfo> ProbeAsync(CancellationToken ct)
        {
            await s.Op("adapter.probe");
            return new AdapterInfo(s.Adapter, s.AdapterGuid, RegisteredGuid, s.AdapterCount, s.AdapterCount > 0 ? "Astrill VPN" : null);
        }

        public async Task RemoveDuplicatesAsync(CancellationToken ct)
        {
            await s.Op("adapter.remove-duplicates");
            s.AdapterCount = Math.Min(s.AdapterCount, 1);
        }

        public async Task<Guid?> RecreateAsync(CancellationToken ct)
        {
            await s.Op("adapter.recreate");
            s.Adapter = AdapterStatus.Down;
            s.AdapterCount = 1;
            s.AdapterGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
            return s.AdapterGuid;
        }

        public async Task ApplyGuidFixupAsync(Guid adapterGuid, CancellationToken ct)
        {
            await s.Op("adapter.fixup");
            s.FixUpGuid(adapterGuid);
        }
    }

    private sealed class FakeRoutes(FakeSystem s) : IRouteProbe
    {
        public async Task<RouteState> ProbeAsync(CancellationToken ct)
        {
            await s.Op("routes.probe");
            var egress = s.Egress;
            string[] targets = ["1.1.1.1", "8.8.8.8", "9.9.9.9", "149.112.112.112", "208.67.222.222"];
            return new RouteState(egress, s.PhysicalRoute, egress.ToString(),
                targets.Select(a => new RouteTarget(a, egress, egress.ToString())).ToArray());
        }
    }

    private sealed class FakeDns(FakeSystem s) : IDnsControl
    {
        public async Task FlushAsync(CancellationToken ct) => await s.Op("dns.flush");

        public async Task<bool> CanResolveAsync(CancellationToken ct)
        {
            await s.Op("dns.resolve");
            return s.DnsWorks;
        }
    }

    private sealed class FakePublicIp(FakeSystem s) : IPublicIpProbe
    {
        public async Task<PublicIpInfo?> ProbeAsync(CancellationToken ct)
        {
            await s.Op("ip.probe");
            return s.PublicIp;
        }
    }
}
