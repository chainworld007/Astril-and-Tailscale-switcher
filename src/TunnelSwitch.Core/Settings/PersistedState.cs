using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.Settings;

public sealed record PersistedState
{
    public VpnMode DesiredMode { get; init; } = VpnMode.Direct;
    public DateTimeOffset? ModeSince { get; init; }
    public IReadOnlyDictionary<VpnMode, PublicIpInfo> LastIpByMode { get; init; } = new Dictionary<VpnMode, PublicIpInfo>();
    public SwitchRecord? LastSwitch { get; init; }
    public StartupBackup Backup { get; init; } = new();

    /// <summary>
    /// Exit nodes seen the last time Tailscale ran. Outside Tailscale mode the service is disabled, so
    /// this list is what the exit-node picker shows.
    /// </summary>
    public IReadOnlyList<ExitNodeSetting> KnownExitNodes { get; init; } = [];

    internal PersistedState Normalize() => this with
    {
        DesiredMode = Enum.IsDefined(DesiredMode) ? DesiredMode : VpnMode.Direct,
        ModeSince = Enum.IsDefined(DesiredMode) ? ModeSince : null,
        Backup = Backup ?? new(),
        LastIpByMode = LastIpByMode ?? new Dictionary<VpnMode, PublicIpInfo>(),
        KnownExitNodes = (KnownExitNodes ?? []).OfType<ExitNodeSetting>()
            .Select(node => node.Normalize()).Where(node => node.IsConfigured).ToArray(),
    };

    public PersistedState WithIp(VpnMode mode, PublicIpInfo ip) =>
        this with { LastIpByMode = new Dictionary<VpnMode, PublicIpInfo>(LastIpByMode) { [mode] = ip } };
}

public sealed record SwitchRecord(VpnMode From, VpnMode To, DateTimeOffset At, string Outcome);

/// <summary>What Tunnel Switch changed in other apps' startup, so uninstall can put it back.</summary>
public sealed record StartupBackup
{
    public string? AstrillRunValue { get; init; }
    public string? AstrillUserSid { get; init; }
    public bool TailscaleShortcutSuppressed { get; init; }
    public ServiceStartType? TailscaleOriginalStartType { get; init; }
}
