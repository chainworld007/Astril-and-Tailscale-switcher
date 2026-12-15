using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TunnelSwitch.Core.Input;
using TunnelSwitch.Core.Installation;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Tailscale;

namespace TunnelSwitch.App.ViewModels;

public sealed record Choice<T>(T Value, string Label);

public sealed record ExitNodeChoice(ExitNodeSetting Setting, string Label)
{
    public override string ToString() => Label;
}

public sealed record InstallIssueRow(string Title, string Detail);

/// <summary>Edits a copy of the settings; nothing is written until Save.</summary>
public partial class SettingsViewModel(
    ISettingsStore settings,
    IStateFile stateFile,
    StateStore store,
    IAppActions actions) : ObservableObject
{
    [ObservableProperty] private bool _launchAtLogin;
    [ObservableProperty] private RestoreMode _restoreMode;
    [ObservableProperty] private string _hotkey = "";
    [ObservableProperty] private string? _hotkeyError;
    [ObservableProperty] private string? _hotkeyTestResult;
    [ObservableProperty] private bool _closeAstrillInTailscaleMode;
    [ObservableProperty] private AdapterFixup _adapterFixup;
    [ObservableProperty] private ExitNodeChoice? _exitNode;
    [ObservableProperty] private string _exitNodeText = "";
    [ObservableProperty] private bool _allowLanAccess;
    [ObservableProperty] private bool _manageTrayApp;
    [ObservableProperty] private FailurePolicy _onFailure;
    [ObservableProperty] private bool _verifyPublicIp;
    [ObservableProperty] private bool _watchdogEnabled;
    [ObservableProperty] private bool _autoRepair;
    [ObservableProperty] private ThemePreference _theme;
    [ObservableProperty] private bool _globalShortcuts;
    [ObservableProperty] private NotificationLevel _notifications;
    [ObservableProperty] private string? _saveError;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _installSummary = "Not checked yet.";
    [ObservableProperty] private string? _installMessage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FixInstallationCommand))]
    private bool _canFixInstall;

    private InstallReport? _installReport;

    public ObservableCollection<InstallIssueRow> InstallIssues { get; } = [];

    public IReadOnlyList<Choice<RestoreMode>> RestoreModes { get; } =
    [
        new(RestoreMode.Last, "The mode I used last"),
        new(RestoreMode.Direct, "Direct (no VPN)"),
        new(RestoreMode.Astrill, "Astrill"),
        new(RestoreMode.Tailscale, "Tailscale"),
    ];

    public IReadOnlyList<Choice<AdapterFixup>> AdapterFixups { get; } =
    [
        new(AdapterFixup.Auto, "Update Astrill's adapter ID automatically"),
        new(AdapterFixup.Off, "Leave Astrill's settings alone"),
    ];

    public IReadOnlyList<Choice<FailurePolicy>> FailurePolicies { get; } =
    [
        new(FailurePolicy.ReturnToPrevious, "Go back to the previous VPN"),
        new(FailurePolicy.StayDirect, "Turn both off"),
    ];

    public IReadOnlyList<Choice<ThemePreference>> Themes { get; } =
    [
        new(ThemePreference.System, "Match Windows"),
        new(ThemePreference.Dark, "Dark"),
        new(ThemePreference.Light, "Light"),
    ];

    public IReadOnlyList<Choice<NotificationLevel>> NotificationLevels { get; } =
    [
        new(NotificationLevel.SwitchesAndErrors, "Switches and errors"),
        new(NotificationLevel.ErrorsOnly, "Errors only"),
        new(NotificationLevel.Off, "Off"),
    ];

    public ObservableCollection<ExitNodeChoice> ExitNodes { get; } = [];

    public string ExitNodeHint => ExitNodes.Count == 0
        ? "Enter the device name shown in Tailscale. Tunnel Switch checks it when connecting."
        : "Pick a device or type its Tailscale name.";

    /// <param name="checkInstallation">Also look for setup left by earlier versions (the Settings page shows it).</param>
    public void Load(bool checkInstallation = false)
    {
        if (checkInstallation)
        {
            _ = CheckInstallation();
        }

        var s = settings.Current;
        LaunchAtLogin = s.Startup.LaunchAtLogin;
        RestoreMode = s.Startup.RestoreMode;
        Hotkey = s.Astrill.Hotkey;
        HotkeyError = null;
        HotkeyTestResult = null;
        CloseAstrillInTailscaleMode = s.Astrill.CloseAppInTailscaleMode;
        AdapterFixup = s.Astrill.AdapterFixup;
        AllowLanAccess = s.Tailscale.AllowLanAccess;
        ManageTrayApp = s.Tailscale.ManageTrayApp;
        OnFailure = s.Switching.OnFailure;
        VerifyPublicIp = s.Switching.VerifyPublicIp;
        WatchdogEnabled = s.Watchdog.Enabled;
        AutoRepair = s.Watchdog.AutoRepair;
        Theme = s.Ui.Theme;
        GlobalShortcuts = s.Ui.GlobalShortcuts;
        Notifications = s.Ui.Notifications;
        SaveError = null;
        LoadExitNodes(s.Tailscale.ExitNode);
    }

    partial void OnHotkeyChanged(string value) =>
        HotkeyError = HotkeyGesture.TryParse(value, out _, out var error) ? null : error;

    [RelayCommand]
    private async Task TestHotkey()
    {
        if (HotkeyError is not null)
        {
            return;
        }

        IsBusy = true;
        HotkeyTestResult = "Pressing the hotkey…";
        try
        {
            HotkeyTestResult = await actions.TestHotkeyAsync(Hotkey);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task SaveAndClose() => ApplyAsync(firstRun: false);

    [RelayCommand]
    private Task FinishFirstRun() => ApplyAsync(firstRun: true);

    [RelayCommand]
    private async Task CheckInstallation()
    {
        InstallMessage = null;
        ApplyInstallation(await actions.CheckInstallationAsync());
    }

    [RelayCommand(CanExecute = nameof(CanFixInstall))]
    private async Task FixInstallation()
    {
        if (IsBusy) return;
        IsBusy = true;
        InstallMessage = "Fixing…";
        try
        {
            ApplyInstallation(await actions.RepairInstallationAsync());
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyInstallation(InstallationResult result)
    {
        if (result.Report is { } report)
        {
            _installReport = report;
            InstallIssues.Clear();
            foreach (var issue in report.Issues)
            {
                InstallIssues.Add(new InstallIssueRow(issue.Title, issue.Detail));
            }

            InstallSummary = report.Summary;
            CanFixInstall = report.NeedsRepair;
        }

        InstallMessage = result.Message;
    }

    private async Task ApplyAsync(bool firstRun)
    {
        if (IsBusy || HotkeyError != null) return;
        var previous = settings.Current.Startup.LaunchAtLogin;
        // The saved preference defaults to on, so an unfinished first run or an earlier version can leave it on
        // with no working task. Re-register whenever the last check found the task missing or outdated.
        var taskNeedsRepair = LaunchAtLogin && _installReport?.Issues.Any(i => i.AffectsLogonTask) == true;
        var updateTask = firstRun || previous != LaunchAtLogin || taskNeedsRepair;
        IsBusy = true;
        try
        {
            if (updateTask)
            {
                SaveError = await actions.ApplyLaunchAtLoginAsync(LaunchAtLogin);
                if (SaveError != null) return;
            }
            if (!Save(navigateHome: true) && updateTask)
                await actions.ApplyLaunchAtLoginAsync(!firstRun && previous);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelEdit() => actions.Navigate(AppPage.Home);

    public bool Save(bool navigateHome)
    {
        if (!HotkeyGesture.TryParse(Hotkey, out var gesture, out var error))
        {
            HotkeyError = error;
            return false;
        }

        var current = settings.Current;
        var next = current with
        {
            Startup = current.Startup with { LaunchAtLogin = LaunchAtLogin, RestoreMode = RestoreMode },
            Astrill = current.Astrill with
            {
                Hotkey = gesture.ToString(),
                CloseAppInTailscaleMode = CloseAstrillInTailscaleMode,
                AdapterFixup = AdapterFixup,
            },
            Tailscale = current.Tailscale with
            {
                ExitNode = ExitNodes.FirstOrDefault(n => n.Label == ExitNodeText)?.Setting
                    ?? new ExitNodeSetting { Name = ExitNodeText.Trim() },
                AllowLanAccess = AllowLanAccess,
                ManageTrayApp = ManageTrayApp,
            },
            Switching = new SwitchingSettings { OnFailure = OnFailure, VerifyPublicIp = VerifyPublicIp },
            Watchdog = new WatchdogSettings { Enabled = WatchdogEnabled, AutoRepair = AutoRepair },
            Ui = new UiSettings { Theme = Theme, Notifications = Notifications, GlobalShortcuts = GlobalShortcuts },
        };

        try
        {
            settings.Save(next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError = $"Couldn't save settings: {ex.Message}";
            return false;
        }

        SaveError = null;
        if (navigateHome)
        {
            actions.Navigate(AppPage.Home);
        }

        return true;
    }

    private void LoadExitNodes(ExitNodeSetting selected)
    {
        var known = new List<ExitNodeSetting>(stateFile.Current.KnownExitNodes);
        if (store.Current.System?.Tailscale.Status is { } status)
        {
            foreach (var peer in status.ExitNodeOptions)
            {
                if (known.All(k => k.Id != peer.Id))
                {
                    known.Add(ExitNodeResolver.ToSetting(peer));
                }
            }
        }

        if (selected.IsConfigured && known.All(k => k.Id != selected.Id))
        {
            known.Insert(0, selected);
        }

        ExitNodes.Clear();
        foreach (var node in known)
        {
            ExitNodes.Add(new ExitNodeChoice(node, node.Ip.Length > 0 ? $"{node.Name}  ·  {node.Ip}" : node.Name));
        }

        ExitNode = ExitNodes.FirstOrDefault(n => selected.Id.Length > 0
            ? n.Setting.Id == selected.Id
            : string.Equals(n.Setting.Name, selected.Name, StringComparison.OrdinalIgnoreCase));
        ExitNodeText = ExitNode?.Label ?? "";
        OnPropertyChanged(nameof(ExitNodeHint));
    }
}
