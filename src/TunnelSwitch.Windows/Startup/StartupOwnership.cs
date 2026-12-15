using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.Windows.Startup;

/// <summary>
/// Takes over logon startup for both VPNs so neither races the restore at sign-in. Every change is
/// recorded in state.json so <see cref="RestoreAsync"/> can put it back on uninstall.
/// </summary>
public sealed class StartupOwnership(
    ITailscaleService tailscale,
    IStateFile stateFile,
    ILogger<StartupOwnership>? logger = null) : IStartupOwnership
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AstrillValue = "Astrill";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Whether Astrill's own sign-in entry is in the current user's Run key.</summary>
    public static bool AstrillAutostartPresent()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        return run?.GetValue(AstrillValue) is not null;
    }

    public async Task EnforceAsync(VpnMode desired, CancellationToken ct)
    {
        using (var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
        {
            if (run?.GetValue(AstrillValue) is string value)
            {
                stateFile.Update(s => s with
                {
                    Backup = s.Backup with { AstrillRunValue = value, AstrillUserSid = Elevation.CurrentUserSid },
                });
                run.DeleteValue(AstrillValue, throwOnMissingValue: false);
                _logger.LogInformation("Removed Astrill's own autostart");
            }
        }

        var info = await tailscale.QueryAsync(ct).ConfigureAwait(false);
        if (!info.Installed)
        {
            return;
        }

        if (desired == VpnMode.Tailscale && info.StartType != ServiceStartType.Manual)
        {
            await tailscale.SetStartTypeAsync(ServiceStartType.Manual, ct).ConfigureAwait(false);
        }
        else if (desired != VpnMode.Tailscale && info.IsStopped && info.StartType != ServiceStartType.Disabled)
        {
            await tailscale.SetStartTypeAsync(ServiceStartType.Disabled, ct).ConfigureAwait(false);
        }

        if (info.StartupShortcutPresent)
        {
            await tailscale.SuppressStartupShortcutAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task RestoreAsync(CancellationToken ct)
    {
        var backup = stateFile.Current.Backup;
        if (backup.TailscaleShortcutSuppressed)
        {
            await tailscale.RestoreStartupShortcutAsync(ct).ConfigureAwait(false);
        }

        if (backup.TailscaleOriginalStartType is { } original and not ServiceStartType.Unknown
            && (await tailscale.QueryAsync(ct).ConfigureAwait(false)).Installed)
        {
            await tailscale.SetStartTypeAsync(original, ct).ConfigureAwait(false);
        }

        if (backup.AstrillRunValue is { } value)
        {
            // A per-machine uninstall may run under SYSTEM. Never restore to the installer's HKCU.
            var sid = backup.AstrillUserSid ?? Elevation.CurrentUserSid;
            using var hive = Registry.Users.OpenSubKey(sid, writable: true)
                ?? throw new InvalidOperationException("Sign in as the original user to restore Astrill startup.");
            using var run = hive.CreateSubKey(RunKey, writable: true);
            if (run.GetValue(AstrillValue) is null)
            {
                run.SetValue(AstrillValue, value);
                _logger.LogInformation("Restored Astrill's autostart");
            }
        }
        stateFile.Update(s => s with { Backup = new StartupBackup() });
    }
}
