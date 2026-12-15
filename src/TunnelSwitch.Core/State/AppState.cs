using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Core.State;

public abstract record AppState;

public sealed record IdleState(VpnMode Mode, bool Verified) : AppState;

public sealed record AwaitingModeChoiceState : AppState;

public sealed record WaitingForNetworkState(VpnMode Desired) : AppState;

/// <summary>Startup restore is about to run; the user can still choose to stay direct.</summary>
public sealed record CountdownState(VpnMode Target, int SecondsLeft) : AppState;

public sealed record SwitchingState(
    VpnMode Target,
    VpnMode From,
    IReadOnlyList<StageProgress> Stages,
    DateTimeOffset StartedAt,
    bool CanCancel,
    bool IsRollback) : AppState
{
    public int CurrentStage
    {
        get
        {
            for (var i = 0; i < Stages.Count; i++)
            {
                if (Stages[i].Status == StageStatus.Running)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}

public sealed record FailedState(
    VpnMode Target,
    string Stage,
    string Reason,
    VpnMode? ReturnedTo,
    bool ReturnFailed) : AppState;

public enum StageStatus
{
    Pending,
    Running,
    Done,
    Failed,
    Cancelled,
}

public sealed record StageProgress(
    string Title,
    StageStatus Status,
    TimeSpan? Duration,
    string? Detail,
    DateTimeOffset? StartedAt);

public enum DriftKind
{
    NoNetwork,
    TailscaleAutostartReturned,
    AstrillDropped,
    ExitNodeOffline,
    Mixed,
    ExitNodeChanged,
}

public enum DriftAction
{
    Repair,
    Reconnect,
    BackToAstrill,
    PickExitNode,
    Fix,
}

public sealed record DriftIssue(
    DriftKind Kind,
    string Title,
    string Message,
    DriftAction? PrimaryAction,
    DriftAction? SecondaryAction = null)
{
    public static DriftIssue ExitNodeChanged { get; } = new(DriftKind.ExitNodeChanged, "Exit node changed",
        "Tailscale is using a different exit node. Reconnect to the selected device.",
        DriftAction.Reconnect, DriftAction.PickExitNode);
}

public sealed record AppSnapshot(
    AppState State,
    VpnMode Desired,
    DateTimeOffset? ModeSince,
    SystemSnapshot? System,
    ModeClassification? Effective,
    DriftIssue? Drift)
{
    public bool IsSwitching => State is SwitchingState;
}
