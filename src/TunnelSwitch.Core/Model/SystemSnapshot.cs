namespace TunnelSwitch.Core.Model;

public sealed record TailscaleState(
    bool Installed,
    ServiceRunState Service,
    ServiceStartType StartType,
    bool StartupShortcutPresent,
    bool TrayAppRunning,
    TailscaleStatus? Status)
{
    public static TailscaleState Absent { get; } =
        new(false, ServiceRunState.NotInstalled, ServiceStartType.Unknown, false, false, null);

    public bool ServiceActive => Service is ServiceRunState.Running or ServiceRunState.StartPending;

    public TailscaleBackend Backend => Status?.Backend ?? TailscaleBackend.Unknown;

    public ExitNodeStatus? ExitNode => Status?.ExitNode;
}

public sealed record AstrillState(
    bool Installed,
    bool AppRunning,
    AstrillProtocol Protocol,
    TunnelPhase Phase,
    AdapterStatus Adapter,
    Guid? AdapterGuid,
    int AdapterCount,
    DateTimeOffset? ConnectedSince)
{
    public static AstrillState Absent { get; } =
        new(false, false, AstrillProtocol.Unknown, TunnelPhase.Disconnected, AdapterStatus.Missing, null, 0, null);
}

public sealed record RouteTarget(string Address, EgressKind Kind, string? InterfaceName);

public sealed record RouteState(
    EgressKind Egress,
    bool HasPhysicalDefaultRoute,
    string? InterfaceName,
    IReadOnlyList<RouteTarget> Targets)
{
    public static RouteState Offline { get; } = new(EgressKind.None, false, null, []);
}

public sealed record PublicIpInfo(
    string Address,
    string? CountryCode,
    string? Country,
    DateTimeOffset CheckedAt,
    string Source);

public sealed record SystemSnapshot(
    DateTimeOffset At,
    TailscaleState Tailscale,
    AstrillState Astrill,
    RouteState Route,
    PublicIpInfo? PublicIp,
    IReadOnlyList<string> ProbeErrors)
{
    public bool IsComplete => ProbeErrors.Count == 0;
}
