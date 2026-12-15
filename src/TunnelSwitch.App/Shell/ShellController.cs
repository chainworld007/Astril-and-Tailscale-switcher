using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Extensions.Logging;
using TunnelSwitch.App.Hosting;
using TunnelSwitch.App.Presentation;
using TunnelSwitch.App.ViewModels;
using TunnelSwitch.App.Views;
using TunnelSwitch.Core.Installation;
using TunnelSwitch.Core.Ipc;
using TunnelSwitch.Core.Input;
using TunnelSwitch.Windows.Input;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Monitoring;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Windows.Shell;
using TunnelSwitch.Windows.Startup;

namespace TunnelSwitch.App.Shell;

/// <summary>Owns the window and tray icon and carries out what the user asks for.</summary>
public sealed class ShellController(
    SwitchCoordinator coordinator,
    StartupReconciler reconciler,
    SnapshotPoller poller,
    StateStore store,
    ISettingsStore settings,
    IStateFile stateFile,
    ScheduledTaskManager tasks,
    IStartupOwnership ownership,
    InstallationDoctor doctor,
    IAstrillController astrill,
    ITailscaleService tailscale,
    HotkeySender hotkeys,
    ThemeManager theme,
    LogBuffer log,
    TimeProvider time,
    ILogger<ShellController> logger) : IAppActions, IDisposable
{
    private readonly TrayIconController _tray = new();
    private MainWindow? _window;
    private GlobalShortcuts? _shortcuts;
    private MainViewModel? _viewModel;
    private DriftKind? _lastDrift;
    private bool _quitting;
    private bool _positioned;
    private int _installNoticeShown;

    public void Start(bool showWindow, bool firstRun)
    {
        theme.Initialize(Application.Current, settings.Current.Ui.Theme);
        settings.Changed += (_, s) => Application.Current.Dispatcher.BeginInvoke(() =>
        {
            logger.LogInformation("{Event} launch={LaunchAtLogin}, restore={RestoreMode}, watchdog={Watchdog}, auto repair={AutoRepair}, IP checks={VerifyPublicIp}",
                TraceKind.SettingsChanged, s.Startup.LaunchAtLogin, s.Startup.RestoreMode, s.Watchdog.Enabled,
                s.Watchdog.AutoRepair, s.Switching.VerifyPublicIp);
            theme.Apply(s.Ui.Theme);
            ApplyShortcuts(s.Ui.GlobalShortcuts);
        });

        var settingsPage = new SettingsViewModel(settings, stateFile, store, this);
        _viewModel = new MainViewModel(store, settings, this, time, settingsPage, log);
        _viewModel.PropertyChanged += OnViewModelChanged;

        _window = new MainWindow(_viewModel, theme);
        _window.Closing += OnWindowClosing;
        _window.IsVisibleChanged += (_, _) => poller.WindowVisible = _window.IsVisible;

        _tray.Create(BuildMenu(), () => ToggleWindow(nearTray: true));
        _tray.Update(_viewModel.View.Tray);
        ApplyShortcuts(settings.Current.Ui.GlobalShortcuts);

        coordinator.Completed += OnSwitchCompleted;
        store.Changed += OnStoreChanged;
        doctor.Checked += OnInstallationChecked;

        if (firstRun)
        {
            Navigate(AppPage.FirstRun);
            if (!Windows.KnownPaths.IsUnderProgramFiles(Environment.ProcessPath!))
                settingsPage.LaunchAtLogin = false;
        }
        else if (showWindow)
        {
            ShowWindow(nearTray: false);
        }
    }

    public Task SwitchAsync(VpnMode mode) => SwitchAsync(mode, SwitchOrigin.User);

    private async Task SwitchAsync(VpnMode mode, SwitchOrigin origin)
    {
        reconciler.Abort();
        try
        {
            var result = await coordinator.SwitchAsync(mode, origin);
            if (result.Outcome == SwitchOutcome.NeedsExitNode)
            {
                Navigate(AppPage.Settings);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Switch to {Mode} crashed", mode);
        }
    }

    public void Cancel() => coordinator.Cancel();

    public void StayDirect()
    {
        if (store.Current.State is CountdownState or WaitingForNetworkState)
        {
            reconciler.StayDirect();
        }
    }

    public async Task RepairAsync()
    {
        try
        {
            await coordinator.SwitchAsync(store.Current.Desired, SwitchOrigin.Repair);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Repair crashed");
        }
    }

    public Task RefreshPublicIpAsync() => poller.RefreshPublicIpAsync();

    public string? OpenLogs()
    {
        try
        {
            var folder = Windows.KnownPaths.LogDirectory;
            if (!System.IO.Directory.Exists(folder)) return "No log folder yet.";
            using var explorer = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder)
            {
                UseShellExecute = true,
            });
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or System.IO.IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Couldn't open the log folder");
            return $"Logs are in {Windows.KnownPaths.LogDirectory}";
        }
    }

    public async Task<string> ExportDiagnosticsAsync()
    {
        var file = System.IO.Path.Combine(Windows.KnownPaths.DataDirectory, $"diagnostics-{time.GetUtcNow():yyyyMMdd-HHmmss-fff}.json");
        try
        {
            var current = store.Current;
            var report = await Task.Run(() => Diagnostics.Serialize(current, log.Timeline));
            await System.IO.File.WriteAllTextAsync(file, report);
            return $"Saved to {file}";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return $"Couldn't save the report. {ex.Message}";
        }
    }

    public async Task<string> TestHotkeyAsync(string hotkey)
    {
        using var lease = coordinator.TryBeginMaintenance();
        if (lease == null) return "Wait for the current switch to finish.";
        if (!HotkeyGesture.TryParse(hotkey, out var gesture, out var error)) return error!;
        try
        {
            if (!(await tailscale.QueryAsync(CancellationToken.None)).IsStopped)
                return "Turn off Tailscale before testing the Astrill hotkey.";

            var before = await astrill.ProbeAsync(CancellationToken.None);
            if (!before.AppRunning)
            {
                return "Start Astrill first, then test the hotkey.";
            }

            await hotkeys.SendAsync(gesture, CancellationToken.None);
            var until = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(500);
                var now = await astrill.ProbeAsync(CancellationToken.None);
                if (now.TunnelRunning != before.TunnelRunning)
                {
                    poller.Wake();
                    return now.TunnelRunning
                        ? "Astrill started connecting, so the hotkey works."
                        : "Astrill disconnected, so the hotkey works.";
                }
            }

            return $"Nothing changed within 15 seconds. Set Astrill's hotkey to {gesture}.";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<string?> ApplyLaunchAtLoginAsync(bool enabled)
    {
        using var lease = coordinator.TryBeginMaintenance();
        if (lease == null) return "Wait for the current switch to finish.";
        try
        {
            if (enabled)
            {
                var alreadyInstalled = tasks.Exists();
                tasks.Install(Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path."));
                try
                {
                    await ownership.EnforceAsync(store.Current.Desired, CancellationToken.None);
                }
                catch when (!alreadyInstalled)
                {
                    tasks.Uninstall();
                    await ownership.RestoreAsync(CancellationToken.None);
                    throw;
                }
            }
            else
            {
                tasks.Uninstall();
                await ownership.RestoreAsync(CancellationToken.None);
            }

            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Updating sign-in startup failed");
            return $"Couldn't update sign-in startup: {ex.Message}";
        }
    }

    public async Task<InstallationResult> CheckInstallationAsync()
    {
        try
        {
            return new InstallationResult(await Task.Run(doctor.Inspect));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Event} installation check crashed", TraceKind.InstallCheck);
            return new InstallationResult(null, $"Couldn't check the installation: {ex.Message}");
        }
    }

    public async Task<InstallationResult> RepairInstallationAsync()
    {
        // Repairs touch the sign-in task and the Tailscale service, like a switch does.
        using var lease = coordinator.TryBeginMaintenance();
        if (lease == null) return new InstallationResult(doctor.Last, "Wait for the current switch to finish.");
        try
        {
            var repair = await Task.Run(() => doctor.RepairAsync(CancellationToken.None));
            return new InstallationResult(repair.After, repair.Summary);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Event} installation repair crashed", TraceKind.InstallRepair);
            return new InstallationResult(doctor.Last, $"Couldn't repair the installation: {ex.Message}");
        }
    }

    public void Navigate(AppPage page)
    {
        _viewModel?.ShowPage(page);
        ShowWindow(nearTray: false);
    }

    public void HideWindow() => _window?.Hide();

    public async void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        reconciler.Abort();
        // Keep the dispatcher and host alive while an atomic step completes and recovery runs.
        await coordinator.ShutdownAsync(Timeout.InfiniteTimeSpan);
        _shortcuts?.Dispose();
        _tray.Dispose();
        Application.Current.Shutdown();
    }

    public async Task<PipeResponse> HandlePipeAsync(PipeRequest request, CancellationToken ct)
    {
        var dispatcher = Application.Current.Dispatcher;
        switch (request.Command)
        {
            case PipeCommand.ShowWindow:
                await dispatcher.InvokeAsync(() => ShowWindow(nearTray: false));
                return new PipeResponse(true);
            case PipeCommand.SwitchMode when request.Mode is { } mode:
                return await dispatcher.InvokeAsync(() =>
                {
                    if (_quitting) return new PipeResponse(false, "Tunnel Switch is shutting down.");
                    if (coordinator.IsBusy) return new PipeResponse(false, "Another switch is in progress.");
                    if (mode == VpnMode.Tailscale && !settings.Current.Tailscale.ExitNode.IsConfigured)
                        return new PipeResponse(false, "Pick an exit node in Settings first.");
                    _ = SwitchAsync(mode, SwitchOrigin.Pipe);
                    return new PipeResponse(true, $"Requested {ModeText.Name(mode)}.");
                });
            default:
                var view = _viewModel?.View;
                return new PipeResponse(true, view is null ? store.Current.Desired.ToString() : $"{view.Status.Headline}. {view.Status.Meta}");
        }
    }

    public void ShowWindow(bool nearTray)
    {
        if (_window is null)
        {
            return;
        }

        if (nearTray || !_positioned)
        {
            PlaceWindow(nearTray);
            _positioned = true;
        }

        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    public void Dispose()
    {
        _shortcuts?.Dispose();
        coordinator.Completed -= OnSwitchCompleted;
        store.Changed -= OnStoreChanged;
        doctor.Checked -= OnInstallationChecked;
        _tray.Dispose();
    }

    // Tell the user once per session; Settings shows the details and the Fix button.
    private void OnInstallationChecked(object? sender, InstallReport report)
    {
        if (!report.NeedsRepair || settings.Current.Ui.Notifications == NotificationLevel.Off) return;
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            var settingsOpen = _window is { IsVisible: true } && _viewModel?.CurrentPage == AppPage.Settings;
            if (settingsOpen || Interlocked.Exchange(ref _installNoticeShown, 1) != 0) return;
            var count = report.Fixable.Count;
            _tray.Notify("Tunnel Switch setup needs attention",
                $"Found {(count == 1 ? "1 problem" : $"{count} problems")} left by an earlier install. Open Settings → Installation to fix {(count == 1 ? "it" : "them")}.",
                true);
        });
    }

    private void ApplyShortcuts(bool enabled)
    {
        if (_window == null || (!enabled && _shortcuts == null)) return;
        if (_shortcuts == null)
        {
            var handle = new WindowInteropHelper(_window).EnsureHandle();
            _shortcuts = new GlobalShortcuts(handle);
            HwndSource.FromHwnd(handle)?.AddHook(HandleShortcut);
        }
        if (!_shortcuts.SetEnabled(enabled))
        {
            _tray.Notify("Global shortcuts unavailable", "Another app is using a shortcut. Use Ctrl+1, Ctrl+2 or Ctrl+0 inside Tunnel Switch.", true);
        }
    }

    private nint HandleShortcut(nint window, int message, nint id, nint key, ref bool handled)
    {
        if (message == GlobalShortcuts.Message && _shortcuts?.Resolve(id) is { } mode)
        {
            handled = true;
            if (!coordinator.IsBusy) _viewModel?.SwitchToCommand.Execute(mode);
        }
        return 0;
    }

    private void ToggleWindow(bool nearTray)
    {
        if (_window is { IsVisible: true, IsActive: true })
        {
            _window.Hide();
        }
        else
        {
            ShowWindow(nearTray);
        }
    }

    private void PlaceWindow(bool nearTray)
    {
        if (_window is null)
        {
            return;
        }

        var area = TrayPlacement.MonitorAtCursor();
        var scale = area.Dpi / 96.0;
        var height = double.IsNaN(_window.Height) || _window.ActualHeight <= 0 ? _window.MinHeight : _window.ActualHeight;
        var widthPx = (int)Math.Round(_window.Width * scale);
        var heightPx = (int)Math.Round(height * scale);
        var (x, y) = nearTray
            ? TrayPlacement.PlacePopup(area, widthPx, heightPx, (int)Math.Round(12 * scale))
            : (area.Work.Left + (area.Work.Width - widthPx) / 2, area.Work.Top + (area.Work.Height - heightPx) / 2);

        _window.WindowStartupLocation = WindowStartupLocation.Manual;
        _window.Left = x / scale;
        _window.Top = y / scale;
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action();
            return item;
        }

        var astrillItem = Item("Astrill", () => _ = SwitchAsync(VpnMode.Astrill));
        var tailscaleItem = Item("Tailscale", () =>
        {
            if (settings.Current.Tailscale.ExitNode.IsConfigured)
            {
                _ = SwitchAsync(VpnMode.Tailscale);
            }
            else
            {
                Navigate(AppPage.Settings);
            }
        });
        var directItem = Item("Turn both off", () => _ = SwitchAsync(VpnMode.Direct));
        var exitNodes = new MenuItem { Header = "Exit node" };
        exitNodes.SubmenuOpened += (_, _) => FillExitNodes(exitNodes);
        exitNodes.Items.Add(new MenuItem { Header = "No exit nodes known yet", IsEnabled = false });

        menu.Opened += (_, _) =>
        {
            var effective = store.Current.Effective?.Mode;
            astrillItem.IsChecked = effective == EffectiveMode.Astrill;
            tailscaleItem.IsChecked = effective == EffectiveMode.Tailscale;
            directItem.IsChecked = effective == EffectiveMode.Direct;
            var busy = coordinator.IsBusy;
            astrillItem.IsEnabled = tailscaleItem.IsEnabled = directItem.IsEnabled = !busy;
        };

        menu.Items.Add(astrillItem);
        menu.Items.Add(tailscaleItem);
        menu.Items.Add(directItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitNodes);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Open", () => ShowWindow(nearTray: true)));
        menu.Items.Add(Item("Settings", () => Navigate(AppPage.Settings)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit", Quit));
        return menu;
    }

    private void FillExitNodes(MenuItem parent)
    {
        parent.Items.Clear();
        var current = settings.Current.Tailscale.ExitNode;
        var known = stateFile.Current.KnownExitNodes;
        if (known.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = "No exit nodes known yet", IsEnabled = false });
            return;
        }

        foreach (var node in known)
        {
            var item = new MenuItem { Header = node.Name, IsChecked = node.Id == current.Id };
            item.Click += (_, _) =>
            {
                settings.Save(settings.Current with { Tailscale = settings.Current.Tailscale with { ExitNode = node } });
                if (store.Current.Desired == VpnMode.Tailscale)
                {
                    _ = RepairAsync();
                }
            };
            parent.Items.Add(item);
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.View) && _viewModel is not null)
        {
            _tray.Update(_viewModel.View.Tray);
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_quitting && !coordinator.IsBusy)
        {
            return;
        }

        e.Cancel = true;
        _window?.Hide();
    }

    private void OnSwitchCompleted(object? sender, SwitchResult result)
    {
        var level = settings.Current.Ui.Notifications;
        if (level == NotificationLevel.Off)
        {
            return;
        }

        var target = ModeText.Name(result.Target);
        var (title, message, isError) = result.Outcome switch
        {
            SwitchOutcome.Succeeded => ($"Switched to {target}", result.Verified
                ? $"Public IP {store.Current.System?.PublicIp?.Address ?? "checked"}."
                : settings.Current.Switching.VerifyPublicIp ? "The public IP check failed." : "Public IP checks are off.", false),
            SwitchOutcome.ReturnedToPrevious => ($"Couldn't switch to {target}", $"{result.Reason} Went back to {result.FinalName}.", true),
            SwitchOutcome.Failed or SwitchOutcome.Rejected => ($"Couldn't switch to {target}", $"Connection: {result.FinalName}. {result.Reason}", true),
            _ => (null, null, false),
        };

        if (title is null || (!isError && level == NotificationLevel.ErrorsOnly))
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(() => _tray.Notify(title, message!, isError));
    }

    private void OnStoreChanged(object? sender, AppSnapshot snapshot)
    {
        if (snapshot.State is CountdownState && _window != null)
        {
            Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (!_window.IsVisible && store.Current.State is CountdownState) ShowWindow(nearTray: true);
            });
        }

        var kind = snapshot.Drift?.Kind;
        if (kind == _lastDrift)
        {
            return;
        }

        _lastDrift = kind;
        if (snapshot.Drift is not { } drift || drift.Kind == DriftKind.NoNetwork || settings.Current.Ui.Notifications == NotificationLevel.Off)
        {
            return;
        }

        Application.Current.Dispatcher.BeginInvoke(() => _tray.Notify(drift.Title, drift.Message, true));
    }
}
