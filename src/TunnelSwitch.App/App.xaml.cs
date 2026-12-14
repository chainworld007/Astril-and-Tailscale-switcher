using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TunnelSwitch.App.Hosting;
using TunnelSwitch.App.Shell;
using TunnelSwitch.App.Views;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Windows.Ipc;

namespace TunnelSwitch.App;

public partial class App : Application
{
    private readonly CommandLineOptions _options;
    private IHost? _host;
    private ILogger? _logger;

    public App(CommandLineOptions options)
    {
        _options = options;
        InitializeComponent();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        if (_options.Gallery)
        {
            RunGallery();
            return;
        }

        var log = new LogBuffer(Dispatcher);
        var builder = AppHost.CreateBuilder(new AppHostOptions(LogToFile: true, log, ReadOnlyFiles: false));
        builder.Services.AddSingleton(_options);
        builder.Services.AddSingleton(log);
        builder.Services.AddSingleton<ThemeManager>();
        builder.Services.AddSingleton<SnapshotPoller>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<SnapshotPoller>());
        builder.Services.AddSingleton<ShellController>();
        builder.Services.AddHostedService<StartupService>();
        builder.Services.AddHostedService(sp => new PipeHostService(
            sp.GetRequiredService<ShellController>().HandlePipeAsync,
            sp.GetRequiredService<ILogger<PipeServer>>()));

        _host = builder.Build();
        _logger = _host.Services.GetRequiredService<ILogger<App>>();
        _logger.LogInformation("Tunnel Switch starting (first run: {FirstRun}, background: {Background})", _options.FirstRun, _options.Background);

        _host.Services.GetRequiredService<ShellController>().Start(showWindow: !_options.Background, firstRun: _options.FirstRun);
        await _host.StartAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host is { } host)
        {
            var coordinator = host.Services.GetRequiredService<SwitchCoordinator>();
            Task.Run(async () =>
            {
                await coordinator.ShutdownAsync(TimeSpan.FromSeconds(5));
                await host.StopAsync(TimeSpan.FromSeconds(5));
            }).Wait(TimeSpan.FromSeconds(12));
            host.Dispose();
        }

        base.OnExit(e);
    }

    private void RunGallery()
    {
        var theme = new ThemeManager();
        theme.Initialize(this, ThemePreference.Dark);
        if (_options.GalleryExport is { } directory)
        {
            var written = GalleryWindow.Export(theme, directory);
            Console.WriteLine($"Wrote {written.Count} images to {directory}");
            Shutdown(0);
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        MainWindow = new GalleryWindow(theme, _options.GalleryState);
        MainWindow.Show();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled UI exception");
        if (_options.Gallery)
        {
            Console.Error.WriteLine(e.Exception);
            Shutdown(1);
        }
        else
        {
            MessageBox.Show(e.Exception.Message, "Tunnel Switch", MessageBoxButton.OK, MessageBoxImage.Error);
            if (_host == null || MainWindow == null) Shutdown(1);
        }

        e.Handled = true;
    }
}
