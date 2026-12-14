using TunnelSwitch.Core.Model;

namespace TunnelSwitch.App.Presentation;

public enum StatusTone
{
    Astrill,
    Tailscale,
    Direct,
    Warning,
    Error,
    Neutral,
}

public enum TileState
{
    Off,
    Switching,
    On,
    Failed,
    NotInstalled,
}

public enum ActivityIcon
{
    Ok,
    Fail,
    Warn,
    Pending,
    Running,
    Cancelled,
}

public enum UiAction
{
    None,
    SwitchDirect,
    Cancel,
    StayDirect,
    Retry,
    Repair,
    BackToAstrill,
    PickExitNode,
}

public enum TrayGlyph
{
    Direct,
    Astrill,
    Tailscale,
}

public sealed record StatusView(
    string Headline,
    StatusTone Tone,
    string? Address,
    string? Country,
    string? Verification,
    bool Verified,
    string Meta,
    string? ActionLabel = null,
    UiAction Action = UiAction.None,
    VpnMode? ActionMode = null,
    string? SecondaryLabel = null,
    UiAction SecondaryAction = UiAction.None)
{
    public bool HasActions => ActionLabel is not null;
}

public sealed record TileView(
    VpnMode Mode,
    string Title,
    string Subtitle,
    string Hint,
    TileState State,
    bool Blocked,
    string PillText,
    string AutomationName);

public sealed record ActivityRow(ActivityIcon Icon, string Label, string Value);

public sealed record FooterView(string Label, UiAction Action, bool Enabled);

public sealed record TrayView(TrayGlyph Glyph, TrayGlyph? SwitchingTo, bool NeedsAttention, string Tooltip);

public sealed record HomeView(
    StatusView Status,
    TileView Astrill,
    TileView Tailscale,
    IReadOnlyList<ActivityRow> Activity,
    FooterView Footer,
    TrayView Tray);
