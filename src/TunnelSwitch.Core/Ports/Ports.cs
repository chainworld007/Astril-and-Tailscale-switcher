using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.Ports;

public sealed record TailscaleServiceInfo(
    bool Installed,
    ServiceRunState State,
    ServiceStartType StartType,
    bool StartupShortcutPresent)
{
    public bool IsRunning => State is ServiceRunState.Running or ServiceRunState.StartPending;

    public bool IsStopped => State is ServiceRunState.Stopped or ServiceRunState.NotInstalled;
}

/// <summary>The Tailscale Windows service and its logon autostart.</summary>
public interface ITailscaleService
{
    Task<TailscaleServiceInfo> QueryAsync(CancellationToken ct);

    Task SetStartTypeAsync(ServiceStartType startType, CancellationToken ct);

    Task StartAsync(CancellationToken ct);

    Task StopAsync(CancellationToken ct);

    Task SuppressStartupShortcutAsync(CancellationToken ct);

    Task RestoreStartupShortcutAsync(CancellationToken ct);
}

/// <summary>The tailscale CLI and the tailscale-ipn tray app.</summary>
public interface ITailscaleClient
{
    bool IsInstalled { get; }

    Task<TailscaleStatus> GetStatusAsync(CancellationToken ct);

    Task UpAsync(CancellationToken ct);

    Task DownAsync(CancellationToken ct);

    /// <param name="ip">The exit node's Tailscale IPv4 address, or null to clear the exit node.</param>
    Task SetExitNodeAsync(string? ip, bool allowLanAccess, CancellationToken ct);

    bool IsTrayAppRunning();

    Task StartTrayAppAsync(CancellationToken ct);

    Task CloseTrayAppAsync(CancellationToken ct);
}

public sealed record AstrillProcessInfo(
    bool Installed,
    bool AppRunning,
    bool TunnelRunning,
    AstrillProtocol Protocol,
    DateTimeOffset? TunnelStartedAt);

public interface IAstrillController
{
    Task<AstrillProcessInfo> ProbeAsync(CancellationToken ct);

    /// <summary>Starts astrill.exe at normal integrity and waits until it can receive its hotkey.</summary>
    Task LaunchAsync(CancellationToken ct);

    /// <summary>Exits astrill.exe; throws if it is still running afterwards.</summary>
    Task ExitAsync(CancellationToken ct);

    /// <summary>Sends one press of Astrill's connect/disconnect toggle.</summary>
    Task PressToggleAsync(CancellationToken ct);

    Task RestartHelperServiceAsync(CancellationToken ct);
}

public sealed record AdapterInfo(AdapterStatus Status, Guid? Guid, Guid? RegisteredGuid, int Count, string? Name)
{
    public bool Healthy => Status != AdapterStatus.Missing && Count == 1;
}

/// <summary>Astrill's legacy Wintun adapter, which every Tailscale service start deletes.</summary>
public interface IAstrillAdapter
{
    Task<AdapterInfo> ProbeAsync(CancellationToken ct);

    Task RemoveDuplicatesAsync(CancellationToken ct);

    /// <returns>The GUID of the new adapter when tapctl reports one.</returns>
    Task<Guid?> RecreateAsync(CancellationToken ct);

    Task ApplyGuidFixupAsync(Guid adapterGuid, CancellationToken ct);
}

public interface IRouteProbe
{
    Task<RouteState> ProbeAsync(CancellationToken ct);
}

public interface IPublicIpProbe
{
    Task<PublicIpInfo?> ProbeAsync(CancellationToken ct);
}

public interface IDnsControl
{
    Task FlushAsync(CancellationToken ct);

    Task<bool> CanResolveAsync(CancellationToken ct);
}

public interface IPowerEvents
{
    event EventHandler? Suspending;

    event EventHandler? Resumed;
}

public interface INetworkEvents
{
    event EventHandler? NetworkChanged;
}

/// <summary>Keeps Astrill's and Tailscale's own logon autostart out of the way.</summary>
public interface IStartupOwnership
{
    Task EnforceAsync(VpnMode desired, CancellationToken ct);

    Task RestoreAsync(CancellationToken ct);
}

public sealed record SwitchPorts(
    ITailscaleService TailscaleService,
    ITailscaleClient Tailscale,
    IAstrillController Astrill,
    IAstrillAdapter Adapter,
    IRouteProbe Routes,
    IDnsControl Dns,
    IPublicIpProbe PublicIp);
