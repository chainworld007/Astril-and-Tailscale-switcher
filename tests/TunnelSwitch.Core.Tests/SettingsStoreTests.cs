using System.Text.Json;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.Core.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TunnelSwitchTests", Guid.NewGuid().ToString("N"));

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Missing_file_gives_the_documented_defaults()
    {
        var store = new SettingsStore(SettingsPath);

        var s = store.Current;

        Assert.True(s.Startup.LaunchAtLogin);
        Assert.Equal(RestoreMode.Last, s.Startup.RestoreMode);
        Assert.Equal("Ctrl+Alt+Shift+A", s.Astrill.Hotkey);
        Assert.True(s.Astrill.CloseAppInTailscaleMode);
        Assert.Equal(AdapterFixup.Auto, s.Astrill.AdapterFixup);
        Assert.False(s.Tailscale.ExitNode.IsConfigured);
        Assert.False(s.Tailscale.AllowLanAccess);
        Assert.True(s.Tailscale.ManageTrayApp);
        Assert.Equal(FailurePolicy.ReturnToPrevious, s.Switching.OnFailure);
        Assert.True(s.Switching.VerifyPublicIp);
        Assert.True(s.Watchdog.Enabled);
        Assert.False(s.Watchdog.AutoRepair);
        Assert.Equal(ThemePreference.System, s.Ui.Theme);
        Assert.Equal(NotificationLevel.SwitchesAndErrors, s.Ui.Notifications);
    }

    [Fact]
    public void Saved_file_uses_camel_case_names_and_enum_strings_from_the_design()
    {
        var store = new SettingsStore(SettingsPath);

        store.Save(new AppSettings());

        using var doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
        var root = doc.RootElement;
        Assert.Equal("Last", root.GetProperty("startup").GetProperty("restoreMode").GetString());
        Assert.Equal("Ctrl+Alt+Shift+A", root.GetProperty("astrill").GetProperty("hotkey").GetString());
        Assert.Equal("Auto", root.GetProperty("astrill").GetProperty("adapterFixup").GetString());
        Assert.Equal("", root.GetProperty("tailscale").GetProperty("exitNode").GetProperty("id").GetString());
        Assert.Equal("ReturnToPrevious", root.GetProperty("switching").GetProperty("onFailure").GetString());
        Assert.Equal("SwitchesAndErrors", root.GetProperty("ui").GetProperty("notifications").GetString());
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Fact]
    public void Saved_settings_load_back_unchanged()
    {
        var saved = new AppSettings
        {
            Tailscale = new TailscaleSettings
            {
                ExitNode = new ExitNodeSetting { Id = "nHomePc1CNTRL", Name = "home-pc", Ip = "100.101.102.103" },
                AllowLanAccess = true,
            },
            Ui = new UiSettings { Theme = ThemePreference.Dark },
        };
        new SettingsStore(SettingsPath).Save(saved);

        var loaded = new SettingsStore(SettingsPath).Current;

        Assert.Equal(saved, loaded);
    }

    [Fact]
    public void Partial_file_keeps_defaults_for_missing_sections()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """{ "ui": { "theme": "Light" } }""");

        var loaded = new SettingsStore(SettingsPath).Current;

        Assert.Equal(ThemePreference.Light, loaded.Ui.Theme);
        Assert.Equal(new AstrillSettings(), loaded.Astrill);
    }

    [Fact]
    public void Explicit_null_sections_restore_defaults_without_discarding_privacy_preferences()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """
            {"startup":null,"astrill":null,"tailscale":null,"watchdog":null,"ui":null,
             "switching":{"verifyPublicIp":false,"onFailure":88}}
            """);
        var expected = new AppSettings { Switching = new SwitchingSettings { VerifyPublicIp = false } };

        Assert.Equal(expected, new SettingsStore(SettingsPath).Current);
        Assert.Equal(expected, JsonFiles.Read<AppSettings>(SettingsPath));
        Assert.True(File.Exists(SettingsPath));
    }

    [Fact]
    public void Nested_nulls_and_undefined_enums_are_normalized_on_load()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """
            {"startup":{"launchAtLogin":false,"restoreMode":87},
             "astrill":{"hotkey":null,"detection":{"adapterName":" ","helperService":null,"openVpnProcess":"custom"}},
             "tailscale":{"exitNode":{"id":null,"name":"  home  ","ip":null},"manageTrayApp":false},
             "ui":{"theme":55,"globalShortcuts":true},"switching":null}
            """);

        var settings = new SettingsStore(SettingsPath).Current;

        Assert.Equal(new AppSettings
        {
            Startup = new StartupSettings { LaunchAtLogin = false },
            Astrill = new AstrillSettings { Detection = new AstrillDetection { OpenVpnProcess = "custom" } },
            Tailscale = new TailscaleSettings { ExitNode = new ExitNodeSetting { Name = "home" }, ManageTrayApp = false },
            Ui = new UiSettings { GlobalShortcuts = true },
        }, settings);
    }

    [Fact]
    public void Null_detection_and_node_are_safe_for_probes_and_switch_preconditions()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, """{"astrill":{"detection":null},"tailscale":{"exitNode":null}}""");
        Assert.Equal(new AppSettings(), new SettingsStore(SettingsPath).Current);
    }

    [Fact]
    public void Invalid_saved_mode_requires_initial_detection_and_preserves_startup_backup()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "state.json");
        File.WriteAllText(path, """
            {"desiredMode":99,"modeSince":"2026-12-14T10:00:00Z","lastIpByMode":null,
             "knownExitNodes":[null,{},{"id":"saved","name":null}],"backup":{"astrillRunValue":"original"}}
            """);
        var state = new StateFile(path).Current;
        Assert.Null(state.ModeSince);
        Assert.Empty(state.LastIpByMode);
        Assert.Equal(new ExitNodeSetting { Id = "saved" }, Assert.Single(state.KnownExitNodes));
        Assert.Equal("original", state.Backup.AstrillRunValue);
    }

    [Fact]
    public void Corrupt_file_is_moved_aside_and_defaults_are_used()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SettingsPath, "{ not json");

        var loaded = new SettingsStore(SettingsPath).Current;

        Assert.Equal(new AppSettings(), loaded);
        Assert.False(File.Exists(SettingsPath));
        Assert.Single(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }

    [Fact]
    public void Save_raises_Changed_with_the_new_settings()
    {
        var store = new SettingsStore(SettingsPath);
        AppSettings? seen = null;
        store.Changed += (_, s) => seen = s;
        var next = new AppSettings { Watchdog = new WatchdogSettings { Enabled = false } };

        store.Save(next);

        Assert.Same(next, seen);
    }

    [Fact]
    public void State_file_round_trips_desired_mode_ips_and_backup()
    {
        var path = Path.Combine(_dir, "state.json");
        var ip = new PublicIpInfo("203.0.113.24", "JP", "Japan", DateTimeOffset.Parse("2026-12-14T10:00:00Z"), "cloudflare");
        new StateFile(path).Update(s => s.WithIp(VpnMode.Astrill, ip) with
        {
            DesiredMode = VpnMode.Astrill,
            Backup = new StartupBackup { AstrillRunValue = "\"C:\\Program Files (x86)\\Astrill\\astrill.exe\" /autostart" },
        });

        var loaded = new StateFile(path).Current;

        Assert.Equal(VpnMode.Astrill, loaded.DesiredMode);
        Assert.Equal(ip, loaded.LastIpByMode[VpnMode.Astrill]);
        Assert.Equal("\"C:\\Program Files (x86)\\Astrill\\astrill.exe\" /autostart", loaded.Backup.AstrillRunValue);
    }
}
