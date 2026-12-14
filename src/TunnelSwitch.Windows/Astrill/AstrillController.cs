using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Input;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Windows.Input;
using TunnelSwitch.Windows.Processes;
using TunnelSwitch.Windows.Security;
using TunnelSwitch.Windows.Services;

namespace TunnelSwitch.Windows.Astrill;

public sealed class AstrillController(
    AstrillLocator locator,
    ISettingsStore settings,
    HotkeySender hotkeys,
    UserSessionLauncher launcher,
    IExecutableVerifier verifier,
    ILogger<AstrillController>? logger = null) : IAstrillController
{
    private const string AppProcessName = "astrill";

    /// <summary>How long a fresh astrill.exe gets to register its global hotkey. Phase 0 (E1/E2) may replace this with a UI Automation check.</summary>
    private static readonly TimeSpan HotkeySettle = TimeSpan.FromSeconds(3);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public Task<AstrillProcessInfo> ProbeAsync(CancellationToken ct) => Task.Run(() =>
    {
        var detection = settings.Current.Astrill.Detection;
        var wireGuard = FindProcess(detection.WireGuardProcess);
        var openVpn = FindProcess(detection.OpenVpnProcess);
        var protocol = wireGuard.Running ? AstrillProtocol.WireGuard
            : openVpn.Running ? AstrillProtocol.StealthVpn
            : AstrillProtocol.Unknown;

        return new AstrillProcessInfo(
            locator.IsInstalled,
            FindProcess(AppProcessName).Running,
            wireGuard.Running || openVpn.Running,
            protocol,
            wireGuard.StartedAt ?? openVpn.StartedAt);
    }, ct);

    public async Task LaunchAsync(CancellationToken ct)
    {
        var path = locator.AppPath ?? throw new StepFailedException("Astrill isn't installed.");
        verifier.EnsureTrusted(path, Publishers.AstrillApp);
        var pid = await launcher.LaunchAsync(path, null, ct).ConfigureAwait(false);

        try
        {
            using var process = Process.GetProcessById(pid);
            await Task.Run(() => process.WaitForInputIdle(15_000), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Couldn't wait for astrill.exe to go idle");
        }

        await Task.Delay(HotkeySettle, ct).ConfigureAwait(false);
    }

    public async Task ExitAsync(CancellationToken ct)
    {
        foreach (var process in Process.GetProcessesByName(AppProcessName))
        {
            using (process)
            {
                if (!string.Equals(process.MainModule?.FileName, locator.AppPath, StringComparison.OrdinalIgnoreCase))
                    throw new StepFailedException("The running Astrill app does not match the installed application.");
                if ((await ProbeAsync(ct).ConfigureAwait(false)).TunnelRunning)
                    throw new StepFailedException("Disconnect Astrill before closing its app.");
                if (process.CloseMainWindow() && await ExitedAsync(process, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                {
                    continue;
                }

                if (process.HasExited) continue;
                if ((await ProbeAsync(ct).ConfigureAwait(false)).TunnelRunning)
                    throw new StepFailedException("Astrill reconnected while closing. Disconnect it and retry.");
                _logger.LogInformation("Closing the disconnected Astrill app {Pid}", process.Id);
                process.Kill();
                await ExitedAsync(process, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }

        if (FindProcess(AppProcessName).Running)
        {
            throw new InvalidOperationException("astrill.exe is still running.");
        }
    }

    public Task PressToggleAsync(CancellationToken ct)
    {
        var text = settings.Current.Astrill.Hotkey;
        if (!HotkeyGesture.TryParse(text, out var gesture, out var error))
        {
            throw new StepFailedException($"Astrill's hotkey setting \"{text}\" is invalid: {error}");
        }

        return hotkeys.SendAsync(gesture, ct);
    }

    public async Task RestartHelperServiceAsync(CancellationToken ct)
    {
        var detection = settings.Current.Astrill.Detection;
        _logger.LogWarning("Restarting {Service} to clear a stuck Astrill tunnel", detection.HelperService);
        try
        {
            await WindowsServiceControl.StopAsync(detection.HelperService, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        finally
        {
            // Restore the helper even if the step deadline expired while the service was stopping.
            await WindowsServiceControl.StartAsync(detection.HelperService, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static (bool Running, DateTimeOffset? StartedAt) FindProcess(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try
        {
            if (processes.Length == 0)
            {
                return (false, null);
            }

            DateTimeOffset? started = null;
            try
            {
                started = new DateTimeOffset(processes.Min(p => p.StartTime));
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            return (true, started);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    private static async Task<bool> ExitedAsync(Process process, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            await process.WaitForExitAsync(ct).WaitAsync(wait, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
