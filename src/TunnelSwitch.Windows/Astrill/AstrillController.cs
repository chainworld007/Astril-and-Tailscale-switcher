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

    /// <summary>A fresh astrill.exe ignores its toggle until it registers the hotkey, which takes longer than 3 s.</summary>
    private static readonly TimeSpan HotkeyRegistrationLimit = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan HotkeyPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Grace after Astrill registers its hotkey and before the first toggle.</summary>
    private static readonly TimeSpan HotkeySettle = TimeSpan.FromSeconds(1);

    /// <summary>The fixed wait used when registration can't be observed.</summary>
    private static readonly TimeSpan UnobservedHotkeySettle = TimeSpan.FromSeconds(3);

    /// <summary>Astrill hides in the tray when its window closes, so this grace usually ends in termination.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(2);

    /// <summary>Termination is asynchronous. A process that reports its exit can stay listed for a moment.</summary>
    private static readonly TimeSpan ExitListingGrace = TimeSpan.FromSeconds(3);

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

        // Registration signals readiness only while no other app holds the gesture.
        HotkeyGesture.TryParse(settings.Current.Astrill.Hotkey, out var gesture, out _);
        if (gesture is not null && HotkeyRegistration.IsTaken(gesture))
        {
            _logger.LogWarning("{Gesture} is already registered by another app, so Astrill may not receive it", gesture);
            gesture = null;
        }

        await launcher.LaunchAsync(path, null, ct).ConfigureAwait(false);
        if (gesture is null)
        {
            await Task.Delay(UnobservedHotkeySettle, ct).ConfigureAwait(false);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        while (!HotkeyRegistration.IsTaken(gesture))
        {
            if (Stopwatch.GetElapsedTime(started) >= HotkeyRegistrationLimit)
            {
                // The connect step still retries the toggle once.
                _logger.LogWarning("Astrill didn't register {Gesture} within {LimitMs} ms",
                    gesture, HotkeyRegistrationLimit.TotalMilliseconds);
                return;
            }

            await Task.Delay(HotkeyPollInterval, ct).ConfigureAwait(false);
        }

        _logger.LogInformation("Astrill registered {Gesture} after {ElapsedMs} ms",
            gesture, Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds));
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
                if (process.CloseMainWindow() && await ExitedAsync(process, CloseGrace, ct).ConfigureAwait(false))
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

        if (!await LeftProcessListAsync(ExitListingGrace, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("astrill.exe is still running.");
        }
    }

    private static async Task<bool> LeftProcessListAsync(TimeSpan wait, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        while (FindProcess(AppProcessName).Running)
        {
            if (Stopwatch.GetElapsedTime(started) >= wait)
            {
                return false;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return true;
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
