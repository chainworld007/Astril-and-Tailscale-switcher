using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.Core.Probing;

public interface ISystemProbe
{
    Task<SystemSnapshot> CaptureAsync(CancellationToken ct);
}

/// <summary>The last public IP seen. It is refreshed only on demand, never by the polling timer.</summary>
public sealed class PublicIpCache
{
    private PublicIpInfo? _latest;

    public PublicIpInfo? Latest => Volatile.Read(ref _latest);

    public void Set(PublicIpInfo? ip) => Volatile.Write(ref _latest, ip);
}

public sealed class SystemProbe(
    SwitchPorts ports,
    PublicIpCache publicIp,
    TimeProvider time,
    ILogger<SystemProbe>? logger = null) : ISystemProbe
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public async Task<SystemSnapshot> CaptureAsync(CancellationToken ct)
    {
        var errors = new List<string>();

        var serviceTask = TryAsync(() => ports.TailscaleService.QueryAsync(ct), "Tailscale service", errors);
        var astrillTask = TryAsync(() => ports.Astrill.ProbeAsync(ct), "Astrill", errors);
        var adapterTask = TryAsync(() => ports.Adapter.ProbeAsync(ct), "Astrill adapter", errors);
        var routeTask = TryAsync(() => ports.Routes.ProbeAsync(ct), "routes", errors);
        await Task.WhenAll(serviceTask, astrillTask, adapterTask, routeTask).ConfigureAwait(false);

        var service = serviceTask.Result;
        var route = routeTask.Result ?? RouteState.Offline;

        TailscaleStatus? status = null;
        if (service is { State: ServiceRunState.Running } && ports.Tailscale.IsInstalled)
        {
            status = await TryAsync(() => ports.Tailscale.GetStatusAsync(ct), "Tailscale status", errors)
                .ConfigureAwait(false);
        }

        var tailscale = service is null || !service.Installed
            ? TailscaleState.Absent
            : new TailscaleState(
                true,
                service.State,
                service.StartType,
                service.StartupShortcutPresent,
                ports.Tailscale.IsTrayAppRunning(),
                status);

        var astrill = BuildAstrill(astrillTask.Result, adapterTask.Result, route);

        return new SystemSnapshot(time.GetUtcNow(), tailscale, astrill, route, publicIp.Latest, errors);
    }

    public static TunnelPhase DerivePhase(bool tunnelRunning, AdapterStatus adapter, EgressKind egress)
    {
        if (!tunnelRunning)
        {
            return egress == EgressKind.Astrill ? TunnelPhase.Disconnecting : TunnelPhase.Disconnected;
        }

        return adapter == AdapterStatus.Up && egress == EgressKind.Astrill
            ? TunnelPhase.Connected
            : TunnelPhase.Connecting;
    }

    private static AstrillState BuildAstrill(AstrillProcessInfo? process, AdapterInfo? adapter, RouteState route)
    {
        if (process is null || !process.Installed)
        {
            return AstrillState.Absent;
        }

        var adapterStatus = adapter?.Status ?? AdapterStatus.Missing;
        var phase = DerivePhase(process.TunnelRunning, adapterStatus, route.Egress);
        return new AstrillState(
            true,
            process.AppRunning,
            process.Protocol,
            phase,
            adapterStatus,
            adapter?.Guid,
            adapter?.Count ?? 0,
            phase == TunnelPhase.Connected ? process.TunnelStartedAt : null);
    }

    private async Task<T?> TryAsync<T>(Func<Task<T>> probe, string name, List<string> errors)
        where T : class
    {
        var started = time.GetTimestamp();
        try
        {
            var result = await probe().ConfigureAwait(false);
            var elapsed = time.GetElapsedTime(started);
            if (elapsed >= TimeSpan.FromSeconds(1))
                _logger.LogDebug("{Event} {Probe} took {ElapsedMs:0.0} ms", TraceKind.SlowProbe, name, elapsed.TotalMilliseconds);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "{Event} {Probe} failed after {ElapsedMs:0.0} ms",
                TraceKind.ProbeFailed, name, time.GetElapsedTime(started).TotalMilliseconds);
            lock (errors)
            {
                errors.Add(name);
            }

            return null;
        }
    }
}
