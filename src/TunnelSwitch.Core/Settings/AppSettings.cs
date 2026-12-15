namespace TunnelSwitch.Core.Settings;

public enum RestoreMode
{
    Last,
    Direct,
    Astrill,
    Tailscale,
}

public enum AdapterFixup
{
    Auto,
    Off,
}

public enum FailurePolicy
{
    ReturnToPrevious,
    StayDirect,
}

public enum ThemePreference
{
    System,
    Dark,
    Light,
}

public enum NotificationLevel
{
    Off,
    ErrorsOnly,
    SwitchesAndErrors,
}

public sealed record AppSettings
{
    public StartupSettings Startup { get; init; } = new();
    public AstrillSettings Astrill { get; init; } = new();
    public TailscaleSettings Tailscale { get; init; } = new();
    public SwitchingSettings Switching { get; init; } = new();
    public WatchdogSettings Watchdog { get; init; } = new();
    public UiSettings Ui { get; init; } = new();

    // Explicit JSON nulls bypass property initializers. Preserve valid sibling preferences.
    internal AppSettings Normalize()
    {
        var startup = Startup ?? new();
        var astrill = Astrill ?? new();
        var detection = astrill.Detection ?? new();
        var defaults = new AstrillDetection();
        var tailscale = Tailscale ?? new();
        var switching = Switching ?? new();
        var ui = Ui ?? new();

        return this with
        {
            Startup = startup with { RestoreMode = Enum.IsDefined(startup.RestoreMode) ? startup.RestoreMode : RestoreMode.Last },
            Astrill = astrill with
            {
                Hotkey = astrill.Hotkey ?? new AstrillSettings().Hotkey,
                AdapterFixup = Enum.IsDefined(astrill.AdapterFixup) ? astrill.AdapterFixup : AdapterFixup.Off,
                Detection = detection with
                {
                    AdapterName = NonBlank(detection.AdapterName, defaults.AdapterName),
                    WireGuardProcess = NonBlank(detection.WireGuardProcess, defaults.WireGuardProcess),
                    OpenVpnProcess = NonBlank(detection.OpenVpnProcess, defaults.OpenVpnProcess),
                    HelperService = NonBlank(detection.HelperService, defaults.HelperService),
                },
            },
            Tailscale = tailscale with { ExitNode = (tailscale.ExitNode ?? new ExitNodeSetting()).Normalize() },
            Switching = switching with { OnFailure = Enum.IsDefined(switching.OnFailure) ? switching.OnFailure : FailurePolicy.ReturnToPrevious },
            Watchdog = Watchdog ?? new(),
            Ui = ui with
            {
                Theme = Enum.IsDefined(ui.Theme) ? ui.Theme : ThemePreference.System,
                Notifications = Enum.IsDefined(ui.Notifications) ? ui.Notifications : NotificationLevel.SwitchesAndErrors,
            },
        };

        static string NonBlank(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    }
}

public sealed record StartupSettings
{
    public bool LaunchAtLogin { get; init; } = true;
    public RestoreMode RestoreMode { get; init; } = RestoreMode.Last;
}

public sealed record AstrillSettings
{
    public string Hotkey { get; init; } = "Ctrl+Alt+Shift+A";
    public bool CloseAppInTailscaleMode { get; init; } = true;
    public AdapterFixup AdapterFixup { get; init; } = AdapterFixup.Auto;
    public AstrillDetection Detection { get; init; } = new();
}

/// <summary>
/// Names Astrill uses today. They live in settings so an Astrill update that renames a process
/// can be absorbed without a new build.
/// </summary>
public sealed record AstrillDetection
{
    public string AdapterName { get; init; } = "Astrill VPN";
    public string WireGuardProcess { get; init; } = "aswgvpnc";
    public string OpenVpnProcess { get; init; } = "asovpnc";
    public string HelperService { get; init; } = "ASOVPNHelper";
}

public sealed record ExitNodeSetting
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Ip { get; init; } = "";

    public bool IsConfigured => Id.Length > 0 || Name.Length > 0;

    internal ExitNodeSetting Normalize() => this with
    {
        Id = Id?.Trim() ?? "",
        Name = Name?.Trim() ?? "",
        Ip = Ip?.Trim() ?? "",
    };
}

public sealed record TailscaleSettings
{
    public ExitNodeSetting ExitNode { get; init; } = new();
    public bool AllowLanAccess { get; init; }
    public bool ManageTrayApp { get; init; } = true;
}

public sealed record SwitchingSettings
{
    public FailurePolicy OnFailure { get; init; } = FailurePolicy.ReturnToPrevious;
    public bool VerifyPublicIp { get; init; } = true;
}

public sealed record WatchdogSettings
{
    public bool Enabled { get; init; } = true;
    public bool AutoRepair { get; init; }
}

public sealed record UiSettings
{
    public bool GlobalShortcuts { get; init; }
    public ThemePreference Theme { get; init; } = ThemePreference.System;
    public NotificationLevel Notifications { get; init; } = NotificationLevel.SwitchesAndErrors;
}
