namespace TunnelSwitch.Core.Model;

/// <summary>The mode the user chose.</summary>
public enum VpnMode
{
    Direct,
    Astrill,
    Tailscale,
}

/// <summary>The mode the probes observe.</summary>
public enum EffectiveMode
{
    Direct,
    Astrill,
    Tailscale,
    Mixed,
    Unknown,
}

public enum AstrillProtocol
{
    Unknown,
    WireGuard,
    StealthVpn,
    OpenVpn,
}

public enum TunnelPhase
{
    Disconnected,
    Connecting,
    Connected,
    Disconnecting,
}

public enum AdapterStatus
{
    Missing,
    Down,
    Up,
}

public enum EgressKind
{
    None,
    Physical,
    Astrill,
    Tailscale,
    Split,
}

public enum ServiceRunState
{
    NotInstalled,
    Stopped,
    StartPending,
    Running,
    StopPending,
    Other,
}

public enum ServiceStartType
{
    Unknown,
    Automatic,
    Manual,
    Disabled,
}

public enum TailscaleBackend
{
    Unknown,
    NoState,
    NeedsLogin,
    NeedsMachineAuth,
    Stopped,
    Starting,
    Running,
}

public static class ModeText
{
    public static string Name(VpnMode mode) => mode switch
    {
        VpnMode.Astrill => "Astrill",
        VpnMode.Tailscale => "Tailscale",
        _ => "Direct",
    };

    public static string Name(AstrillProtocol protocol) => protocol switch
    {
        AstrillProtocol.WireGuard => "WireGuard",
        AstrillProtocol.StealthVpn => "StealthVPN",
        AstrillProtocol.OpenVpn => "OpenVPN",
        _ => "Unknown protocol",
    };

    public static string Name(EgressKind egress) => egress switch
    {
        EgressKind.Physical => "your normal connection",
        EgressKind.Astrill => "Astrill",
        EgressKind.Tailscale => "Tailscale",
        EgressKind.Split => "more than one interface",
        _ => "no interface",
    };

    public static EffectiveMode ToEffective(VpnMode mode) => mode switch
    {
        VpnMode.Astrill => EffectiveMode.Astrill,
        VpnMode.Tailscale => EffectiveMode.Tailscale,
        _ => EffectiveMode.Direct,
    };
}
