using TunnelSwitch.App.Presentation;
using TunnelSwitch.App.Shell;
using TunnelSwitch.App.ViewModels;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;

namespace TunnelSwitch.App.Tests;

public class ViewModelTests
{
    private sealed class RecordingActions : IAppActions
    {
        public List<string> Calls { get; } = [];
        public string? StartupError { get; set; }

        public Task SwitchAsync(VpnMode mode) { Calls.Add($"switch:{mode}"); return Task.CompletedTask; }
        public void Cancel() => Calls.Add("cancel");
        public void StayDirect() => Calls.Add("stay-direct");
        public Task RepairAsync() { Calls.Add("repair"); return Task.CompletedTask; }
        public Task RefreshPublicIpAsync() { Calls.Add("refresh-ip"); return Task.CompletedTask; }
        public Task<string> ExportDiagnosticsAsync() => Task.FromResult("Report saved.");
        public string? OpenLogs() => null;
        public Task<string> TestHotkeyAsync(string hotkey) { Calls.Add($"test-hotkey:{hotkey}"); return Task.FromResult("ok"); }
        public Task<string?> ApplyLaunchAtLoginAsync(bool enabled) { Calls.Add($"launch-at-login:{enabled}"); return Task.FromResult(StartupError); }
        public void Navigate(AppPage page) => Calls.Add($"navigate:{page}");
        public void HideWindow() => Calls.Add("hide");
        public void Quit() => Calls.Add("quit");
    }

    private static (MainViewModel ViewModel, RecordingActions Actions, SettingsStore Settings, StateFile StateFile) Create(
        string galleryState, AppSettings? settings = null)
    {
        var state = GalleryStates.All.Single(s => s.Name == galleryState);
        var store = new StateStore();
        store.Update(_ => state.Snapshot);
        var settingsStore = new SettingsStore(null);
        settingsStore.Save(settings ?? state.Settings);
        var stateFile = new StateFile(null);
        var actions = new RecordingActions();
        var page = new SettingsViewModel(settingsStore, stateFile, store, actions);
        var viewModel = new MainViewModel(store, settingsStore, actions, TimeProvider.System, page, live: false);
        return (viewModel, actions, settingsStore, stateFile);
    }

    [Fact]
    public void Global_shortcuts_require_an_explicit_opt_in_and_the_option_round_trips()
    {
        var (vm, _, settings, _) = Create("direct");
        vm.SettingsPage.Load();
        Assert.False(vm.SettingsPage.GlobalShortcuts);
        vm.SettingsPage.GlobalShortcuts = true;
        Assert.True(vm.SettingsPage.Save(false));
        Assert.True(settings.Current.Ui.GlobalShortcuts);
        vm.SettingsPage.Load();
        Assert.True(vm.SettingsPage.GlobalShortcuts);
    }

    [Fact]
    public async Task Hotkey_test_uses_the_edit_without_persisting_setup()
    {
        var (vm, actions, settings, _) = Create("direct");
        var original = settings.Current;
        var page = vm.SettingsPage;
        page.Load();
        page.Hotkey = "Ctrl+Shift+F8";
        page.LaunchAtLogin = false;
        await page.TestHotkeyCommand.ExecuteAsync(null);
        Assert.Equal(["test-hotkey:Ctrl+Shift+F8"], actions.Calls);
        Assert.Same(original, settings.Current);
        Assert.False(page.IsBusy);
    }

    [Fact]
    public async Task Failed_startup_change_keeps_the_old_preference_and_can_be_retried()
    {
        var (vm, actions, settings, _) = Create("direct");
        var page = vm.SettingsPage;
        page.Load();
        page.LaunchAtLogin = false;
        actions.StartupError = "Task access denied.";
        await page.SaveAndCloseCommand.ExecuteAsync(null);
        Assert.Equal(actions.StartupError, page.SaveError);
        Assert.True(settings.Current.Startup.LaunchAtLogin);
        actions.StartupError = null;
        await page.SaveAndCloseCommand.ExecuteAsync(null);
        Assert.False(settings.Current.Startup.LaunchAtLogin);
        Assert.Equal(["launch-at-login:False", "launch-at-login:False", "navigate:Home"], actions.Calls);
    }

    [Fact]
    public void Offline_first_run_allows_a_name_until_tailscale_can_resolve_the_id()
    {
        var (vm, _, settings, _) = Create("direct", new AppSettings());
        vm.SettingsPage.Load();
        vm.SettingsPage.ExitNodeText = "  home-node  ";
        Assert.True(vm.SettingsPage.Save(false));
        Assert.Equal(new ExitNodeSetting { Name = "home-node" }, settings.Current.Tailscale.ExitNode);
    }

    [Fact]
    public void Clicking_a_tile_switches_to_its_mode()
    {
        var (vm, actions, _, _) = Create("direct");

        vm.SwitchToCommand.Execute(VpnMode.Astrill);

        Assert.Equal(["switch:Astrill"], actions.Calls);
    }

    [Fact]
    public void Tailscale_without_an_exit_node_opens_settings_instead_of_switching()
    {
        var (vm, actions, _, _) = Create("astrill-on", new AppSettings());

        vm.SwitchToCommand.Execute(VpnMode.Tailscale);

        Assert.Equal(["navigate:Settings"], actions.Calls);
    }

    [Fact]
    public void Tiles_do_nothing_while_a_switch_runs()
    {
        var (vm, actions, _, _) = Create("switching");

        vm.SwitchToCommand.Execute(VpnMode.Astrill);
        vm.SwitchToCommand.Execute(VpnMode.Tailscale);

        Assert.Empty(actions.Calls);
    }

    [Fact]
    public void Not_installed_tile_does_nothing()
    {
        var (vm, actions, _, _) = Create("tailscale-not-installed", GalleryStates.All[0].Settings);

        vm.SwitchToCommand.Execute(VpnMode.Tailscale);

        Assert.Empty(actions.Calls);
    }

    [Theory]
    [InlineData("switching", "cancel")]
    [InlineData("startup-countdown", "stay-direct")]
    [InlineData("astrill-on", "switch:Direct")]
    public void Footer_runs_its_action(string state, string expected)
    {
        var (vm, actions, _, _) = Create(state);

        vm.FooterCommand.Execute(null);

        Assert.Equal([expected], actions.Calls);
    }

    [Theory]
    [InlineData("returned", "switch:Tailscale")]
    [InlineData("drift-astrill-dropped", "repair")]
    [InlineData("exit-node-offline", "switch:Astrill")]
    public void Status_action_runs_the_recovery(string state, string expected)
    {
        var (vm, actions, _, _) = Create(state);

        vm.StatusActionCommand.Execute(null);

        Assert.Equal([expected], actions.Calls);
    }

    [Fact]
    public void Pick_another_exit_node_opens_settings()
    {
        var (vm, actions, _, _) = Create("exit-node-offline");

        vm.StatusSecondaryCommand.Execute(null);

        Assert.Equal(["navigate:Settings"], actions.Calls);
    }

    [Fact]
    public void Settings_save_normalizes_the_hotkey_and_keeps_other_sections()
    {
        var (vm, _, settings, _) = Create("astrill-on");
        var page = vm.SettingsPage;
        page.Load();

        page.Hotkey = "shift + ctrl + f9";
        page.Theme = ThemePreference.Light;
        var saved = page.Save(navigateHome: false);

        Assert.True(saved);
        Assert.Equal("Ctrl+Shift+F9", settings.Current.Astrill.Hotkey);
        Assert.Equal(ThemePreference.Light, settings.Current.Ui.Theme);
        Assert.Equal("nHomePc1CNTRL", settings.Current.Tailscale.ExitNode.Id);
    }

    [Fact]
    public void Invalid_hotkey_blocks_saving()
    {
        var (vm, _, settings, _) = Create("astrill-on");
        var page = vm.SettingsPage;
        page.Load();

        page.Hotkey = "A";
        var saved = page.Save(navigateHome: false);

        Assert.False(saved);
        Assert.Equal("Use at least one of Ctrl, Alt, Shift or Win so the key never types into another app.", page.HotkeyError);
        Assert.Equal("Ctrl+Alt+Shift+A", settings.Current.Astrill.Hotkey);
    }

    [Fact]
    public void Exit_node_picker_lists_remembered_nodes_and_keeps_the_configured_one_selected()
    {
        var (vm, _, _, stateFile) = Create("astrill-on");
        stateFile.Update(s => s with
        {
            KnownExitNodes =
            [
                new ExitNodeSetting { Id = "nVps3CNTRL", Name = "vps-tokyo", Ip = "100.70.8.9" },
                new ExitNodeSetting { Id = "nHomePc1CNTRL", Name = "home-pc", Ip = "100.101.102.103" },
            ],
        });

        vm.SettingsPage.Load();

        Assert.Equal(["vps-tokyo  ·  100.70.8.9", "home-pc  ·  100.101.102.103"], vm.SettingsPage.ExitNodes.Select(n => n.Label));
        Assert.Equal("nHomePc1CNTRL", vm.SettingsPage.ExitNode?.Setting.Id);
    }

    [Fact]
    public async Task First_run_finish_always_applies_sign_in_startup()
    {
        var (vm, actions, _, _) = Create("direct");
        vm.SettingsPage.Load();

        await vm.SettingsPage.FinishFirstRunCommand.ExecuteAsync(null);

        Assert.Equal(["launch-at-login:True", "navigate:Home"], actions.Calls);
    }

    [Theory]
    [InlineData(TrayGlyph.Astrill, null, false, IconBranch.Full, IconBranch.Dim, false)]
    [InlineData(TrayGlyph.Tailscale, null, false, IconBranch.Dim, IconBranch.Full, false)]
    [InlineData(TrayGlyph.Direct, null, false, IconBranch.Dim, IconBranch.Dim, true)]
    [InlineData(TrayGlyph.Astrill, TrayGlyph.Tailscale, true, IconBranch.Dim, IconBranch.Full, false)]
    [InlineData(TrayGlyph.Astrill, TrayGlyph.Tailscale, false, IconBranch.Dim, IconBranch.Dim, false)]
    public void Tray_icon_lights_the_active_or_target_branch(
        TrayGlyph glyph, TrayGlyph? switchingTo, bool blinkOn, IconBranch left, IconBranch right, bool hollow)
    {
        var state = TrayIconController.StateFor(new TrayView(glyph, switchingTo, false, ""), blinkOn, lightTaskbar: false);

        Assert.Equal(new TrayIconState(left, right, hollow, false, false), state);
    }
}
