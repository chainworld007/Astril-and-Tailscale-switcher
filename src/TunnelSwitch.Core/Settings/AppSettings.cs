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
