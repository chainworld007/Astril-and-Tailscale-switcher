using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TunnelSwitch.App.Hosting;
using TunnelSwitch.App.Presentation;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;

namespace TunnelSwitch.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly StateStore _store;
    private readonly ISettingsStore _settings;
    private readonly IAppActions _actions;
    private readonly TimeProvider _time;
    private readonly DispatcherTimer? _clock;

    [ObservableProperty]
    private HomeView _view;

    [ObservableProperty]
    private bool _isDetailsOpen;

    [ObservableProperty]
    private string? _exportMessage;

    [ObservableProperty]
    private AppPage _currentPage = AppPage.Home;

    public MainViewModel(
        StateStore store,
        ISettingsStore settings,
        IAppActions actions,
        TimeProvider time,
        SettingsViewModel settingsPage,
        LogBuffer? log = null,
        bool live = true)
    {
        _store = store;
        _settings = settings;
        _actions = actions;
        _time = time;
        SettingsPage = settingsPage;
        LogLines = log?.Lines ?? new ReadOnlyObservableCollection<string>([]);
        _view = StatusPresenter.Present(store.Current, settings.Current, time.GetUtcNow());

        if (!live)
        {
            return;
        }

        var dispatcher = Dispatcher.CurrentDispatcher;
        store.Changed += (_, _) => dispatcher.BeginInvoke(Refresh);
        settings.Changed += (_, _) => dispatcher.BeginInvoke(Refresh);
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), dispatcher);
        _clock.Start();
    }

    public SettingsViewModel SettingsPage { get; }

    public ReadOnlyObservableCollection<string> LogLines { get; }

    public event EventHandler<AppPage>? PageChanged;

    public void Refresh() => View = StatusPresenter.Present(_store.Current, _settings.Current, _time.GetUtcNow());

    public void ShowPage(AppPage page)
    {
        if (page is AppPage.Settings or AppPage.FirstRun)
        {
            SettingsPage.Load(checkInstallation: page == AppPage.Settings);
        }

        CurrentPage = page;
    }

    partial void OnCurrentPageChanged(AppPage value) => PageChanged?.Invoke(this, value);

    [RelayCommand]
    private void SwitchTo(VpnMode mode)
    {
        var tile = mode switch
        {
            VpnMode.Astrill => View.Astrill,
            VpnMode.Tailscale => View.Tailscale,
            _ => null,
        };

        if (View.Footer.Action == UiAction.Cancel || tile is { Blocked: true } or { State: TileState.NotInstalled or TileState.Switching })
        {
            return;
        }

        if (mode == VpnMode.Tailscale && !_settings.Current.Tailscale.ExitNode.IsConfigured)
        {
            _actions.Navigate(AppPage.Settings);
            return;
        }

        _ = _actions.SwitchAsync(mode);
    }

    [RelayCommand]
    private void Footer() => Run(View.Footer.Action, null);

    [RelayCommand]
    private void StatusAction() => Run(View.Status.Action, View.Status.ActionMode);

    [RelayCommand]
    private void StatusSecondary() => Run(View.Status.SecondaryAction, null);

    [RelayCommand]
    private void ToggleDetails() => IsDetailsOpen = !IsDetailsOpen;

    [RelayCommand]
    private void OpenSettings() => _actions.Navigate(CurrentPage == AppPage.Settings ? AppPage.Home : AppPage.Settings);

    [RelayCommand]
    private void GoHome() => _actions.Navigate(AppPage.Home);

    [RelayCommand]
    private void Hide() => _actions.HideWindow();

    [RelayCommand]
    private Task RefreshIp() => _actions.RefreshPublicIpAsync();

    [RelayCommand]
    private async Task ExportDiagnostics() => ExportMessage = await _actions.ExportDiagnosticsAsync();

    [RelayCommand]
    private void OpenLogs() => ExportMessage = _actions.OpenLogs() ?? string.Empty;

    private void Run(UiAction action, VpnMode? mode)
    {
        switch (action)
        {
            case UiAction.SwitchDirect:
                _ = _actions.SwitchAsync(VpnMode.Direct);
                break;
            case UiAction.Cancel:
                _actions.Cancel();
                break;
            case UiAction.StayDirect:
                _actions.StayDirect();
                break;
            case UiAction.Retry when mode is { } target:
                _ = _actions.SwitchAsync(target);
                break;
            case UiAction.Repair:
                _ = _actions.RepairAsync();
                break;
            case UiAction.BackToAstrill:
                _ = _actions.SwitchAsync(VpnMode.Astrill);
                break;
            case UiAction.PickExitNode:
                _actions.Navigate(AppPage.Settings);
                break;
        }
    }
}
