using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using TunnelSwitch.Core.Monitoring;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Windows;
using TunnelSwitch.Windows.Astrill;
using TunnelSwitch.Windows.Input;
using TunnelSwitch.Windows.Network;
using TunnelSwitch.Windows.Processes;
using TunnelSwitch.Windows.Security;
using TunnelSwitch.Windows.Startup;
using TunnelSwitch.Windows.Tailscale;

namespace TunnelSwitch.App.Hosting;

public sealed record AppHostOptions(bool LogToFile, LogBuffer? LogBuffer, bool ReadOnlyFiles);

public static class AppHost
{
    public static HostApplicationBuilder CreateBuilder(AppHostOptions options)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Services.AddSerilog((_, logging) =>
        {
            logging.MinimumLevel.Debug()
                .MinimumLevel.Override("Microsoft", LogEventLevel.Warning);
            if (options.LogToFile)
            {
                logging.WriteTo.File(
                    Path.Combine(KnownPaths.LogDirectory, "tunnelswitch-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");
            }

            if (options.LogBuffer is { } buffer)
            {
                logging.WriteTo.Sink(buffer, LogEventLevel.Information);
            }
        });

        AddCore(builder.Services, options.ReadOnlyFiles ? null : KnownPaths.SettingsFile, options.ReadOnlyFiles ? null : KnownPaths.StateFile,
            readOnlySource: options.ReadOnlyFiles);
        return builder;
    }

    /// <param name="readOnlySource">Load settings and state from disk but never write them (probe mode).</param>
    public static void AddCore(IServiceCollection services, string? settingsPath, string? statePath, bool readOnlySource = false)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISettingsStore>(sp =>
        {
            var store = new SettingsStore(settingsPath, sp.GetService<ILogger<SettingsStore>>());
            if (readOnlySource && File.Exists(KnownPaths.SettingsFile))
            {
                TryLoadReadOnly(store, KnownPaths.SettingsFile);
            }

            return store;
        });
        services.AddSingleton<IStateFile>(sp =>
        {
            var file = new StateFile(statePath, sp.GetService<ILogger<StateFile>>());
            if (readOnlySource && File.Exists(KnownPaths.StateFile))
            {
                try
                {
                    var persisted = JsonFiles.Read<PersistedState>(KnownPaths.StateFile);
                    if (persisted is not null)
                    {
                        file.Update(_ => persisted);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                }
            }

            return file;
        });
        services.AddSingleton(sp =>
        {
            var state = sp.GetRequiredService<IStateFile>().Current;
            return new StateStore(state.DesiredMode, state.ModeSince);
        });
        services.AddSingleton<PublicIpCache>();
        services.AddSingleton(SwitchTimings.Default);
        services.AddSingleton(ReconcilerTimings.Default);

        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IExecutableVerifier, ExecutableVerifier>();
        services.AddSingleton<UserSessionLauncher>();
        services.AddSingleton<HotkeySender>();
        services.AddSingleton<AstrillLocator>();
        services.AddSingleton<ITailscaleService, TailscaleService>();
        services.AddSingleton<ITailscaleClient, TailscaleCliClient>();
        services.AddSingleton<IAstrillController, AstrillController>();
        services.AddSingleton<IAstrillAdapter, AstrillAdapterService>();
        services.AddSingleton<RouteProbe>();
        services.AddSingleton<IRouteProbe>(sp => sp.GetRequiredService<RouteProbe>());
        services.AddSingleton<IDnsControl, DnsControl>();
        services.AddSingleton<IPublicIpProbe, PublicIpProbe>();
        services.AddSingleton(sp => new SwitchPorts(
            sp.GetRequiredService<ITailscaleService>(),
            sp.GetRequiredService<ITailscaleClient>(),
            sp.GetRequiredService<IAstrillController>(),
            sp.GetRequiredService<IAstrillAdapter>(),
            sp.GetRequiredService<IRouteProbe>(),
            sp.GetRequiredService<IDnsControl>(),
            sp.GetRequiredService<IPublicIpProbe>()));

        services.AddSingleton<IPowerEvents, PowerEvents>();
        services.AddSingleton<INetworkEvents, NetworkEvents>();
        services.AddSingleton<PlanBuilder>();
        services.AddSingleton<SwitchCoordinator>();
        services.AddSingleton<ISystemProbe, SystemProbe>();
        services.AddSingleton<Watchdog>();
        services.AddSingleton<StartupReconciler>();
        services.AddSingleton<IStartupOwnership, StartupOwnership>();
        services.AddSingleton<ScheduledTaskManager>();
    }

    private static void TryLoadReadOnly(SettingsStore store, string path)
    {
        try
        {
            if (JsonFiles.Read<AppSettings>(path) is { } settings)
            {
                store.Save(settings);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
        }
    }
}
