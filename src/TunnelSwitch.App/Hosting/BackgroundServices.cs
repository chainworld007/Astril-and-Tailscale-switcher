using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TunnelSwitch.Core.Installation;
using TunnelSwitch.Core.Ipc;
using TunnelSwitch.Core.Monitoring;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Windows.Ipc;
using TunnelSwitch.Windows.Startup;

namespace TunnelSwitch.App.Hosting;

/// <summary>
/// Takes over VPN autostart, checks for setup left by earlier versions, then restores the chosen mode
/// once a network is up.
/// </summary>
public sealed class StartupService(
    CommandLineOptions options,
    SwitchCoordinator coordinator,
    StartupReconciler reconciler,
    IStartupOwnership ownership,
    ScheduledTaskManager tasks,
    InstallationDoctor doctor,
    ISettingsStore settings,
    StateStore store,
    ILogger<StartupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var restore = options.Background && !options.FirstRun && settings.Current.Startup.LaunchAtLogin;
        logger.LogInformation("{Event} restore={Restore}, initial setup={InitialSetup}, desired={Desired}, policy={RestoreMode}",
            TraceKind.Startup, restore, store.Current.ModeSince == null, store.Current.Desired, settings.Current.Startup.RestoreMode);
        if (restore && store.Current.ModeSince != null)
        {
            try
            {
                using var lease = coordinator.TryBeginMaintenance();
                if (lease != null && tasks.Exists())
                    await ownership.EnforceAsync(store.Current.Desired, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Couldn't take over VPN autostart");
            }
        }

        // After the takeover above, so a VPN autostart it just removed isn't reported. First run has no task yet.
        if (!options.FirstRun)
        {
            try
            {
                doctor.Inspect();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "{Event} installation check failed", TraceKind.InstallCheck);
            }
        }

        try
        {
            if (restore || store.Current.ModeSince == null)
            {
                await reconciler.RunAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Startup restore failed");
        }
    }
}

public sealed class PipeHostService(
    Func<PipeRequest, CancellationToken, Task<PipeResponse>> handler,
    ILogger<PipeServer> pipeLogger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new PipeServer(handler, pipeLogger).RunAsync(stoppingToken);
}
