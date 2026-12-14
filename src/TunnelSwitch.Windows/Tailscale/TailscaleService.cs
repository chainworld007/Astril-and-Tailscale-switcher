using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Windows.Services;

namespace TunnelSwitch.Windows.Tailscale;

/// <summary>The Tailscale Windows service plus the Startup shortcut its installer drops.</summary>
public sealed class TailscaleService(IStateFile stateFile, ILogger<TailscaleService>? logger = null) : ITailscaleService
{
    public const string ServiceName = "Tailscale";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private static string SuppressedShortcut => Path.Combine(KnownPaths.SuppressedDirectory, "Tailscale.lnk");

    public Task<TailscaleServiceInfo> QueryAsync(CancellationToken ct) => Task.Run(() =>
    {
        var service = WindowsServiceControl.Query(ServiceName);
        return new TailscaleServiceInfo(
            service.Installed,
            service.State,
            service.StartType,
            File.Exists(KnownPaths.TailscaleStartupShortcut));
    }, ct);

    public Task SetStartTypeAsync(ServiceStartType startType, CancellationToken ct) => Task.Run(() =>
    {
        var current = WindowsServiceControl.Query(ServiceName);
        if (!current.Installed || current.StartType == startType)
        {
            return;
        }

        if (stateFile.Current.Backup.TailscaleOriginalStartType is null)
        {
            stateFile.Update(s => s with { Backup = s.Backup with { TailscaleOriginalStartType = current.StartType } });
        }

        WindowsServiceControl.SetStartType(ServiceName, startType);
        _logger.LogInformation("Tailscale service start type {From} -> {To}", current.StartType, startType);
    }, ct);

    public Task StartAsync(CancellationToken ct) =>
        WindowsServiceControl.StartAsync(ServiceName, TimeSpan.FromSeconds(25), ct);

    public Task StopAsync(CancellationToken ct) =>
        WindowsServiceControl.StopAsync(ServiceName, TimeSpan.FromSeconds(25), ct);

    public Task SuppressStartupShortcutAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (!File.Exists(KnownPaths.TailscaleStartupShortcut))
        {
            return;
        }

        Directory.CreateDirectory(KnownPaths.SuppressedDirectory);
        stateFile.Update(s => s with { Backup = s.Backup with { TailscaleShortcutSuppressed = true } });
        File.Move(KnownPaths.TailscaleStartupShortcut, SuppressedShortcut, overwrite: true);
        _logger.LogInformation("Moved Tailscale's Startup shortcut to {Path}", SuppressedShortcut);
    }, ct);

    public Task RestoreStartupShortcutAsync(CancellationToken ct) => Task.Run(() =>
    {
        if (File.Exists(SuppressedShortcut) && !File.Exists(KnownPaths.TailscaleStartupShortcut))
        {
            File.Move(SuppressedShortcut, KnownPaths.TailscaleStartupShortcut);
            _logger.LogInformation("Restored Tailscale's Startup shortcut");
        }

        stateFile.Update(s => s with { Backup = s.Backup with { TailscaleShortcutSuppressed = false } });
    }, ct);
}
