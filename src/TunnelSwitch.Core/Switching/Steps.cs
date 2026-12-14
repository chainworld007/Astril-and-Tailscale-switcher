namespace TunnelSwitch.Core.Switching;

public enum StepSeverity
{
    /// <summary>Failure stops the plan.</summary>
    Hard,

    /// <summary>Failure keeps the new mode but marks it "not verified".</summary>
    Soft,

    /// <summary>Failure is logged; a later hard step covers the same outcome.</summary>
    BestEffort,
}

public readonly record struct StepCheck(bool Ok, string? Detail)
{
    public static StepCheck Pass { get; } = new(true, null);

    public static StepCheck Fail(string detail) => new(false, detail);

    public static StepCheck From(bool ok, string failureDetail) => ok ? Pass : Fail(failureDetail);
}

/// <summary>
/// One idempotent action. The coordinator calls <see cref="IsSatisfiedAsync"/>, then
/// <see cref="ApplyAsync"/> only when needed, then polls <see cref="VerifyAsync"/> until it
/// passes or <see cref="Timeout"/> runs out.
/// </summary>
public interface ISwitchStep
{
    string Title { get; }

    // A displayed title may include a device name. Keep the trace label constant.
    string LogTitle => Title;

    bool HasAction => true;

    TimeSpan Timeout { get; }

    StepSeverity Severity { get; }

    Task<bool> IsSatisfiedAsync(CancellationToken ct);

    Task ApplyAsync(CancellationToken ct);

    Task<StepCheck> VerifyAsync(CancellationToken ct);
}

/// <summary>A failure that waiting will not fix, such as Tailscale needing sign-in.</summary>
public sealed class StepFailedException(string message) : Exception(message);

public sealed class DelegateStep(
    string title,
    TimeSpan timeout,
    Func<CancellationToken, Task<StepCheck>> verify,
    Func<CancellationToken, Task>? apply = null,
    Func<CancellationToken, Task<bool>>? isSatisfied = null,
    StepSeverity severity = StepSeverity.Hard,
    string? logTitle = null) : ISwitchStep
{
    public string Title => title;

    public string LogTitle => logTitle ?? title;

    public bool HasAction => apply != null;

    public TimeSpan Timeout => timeout;

    public StepSeverity Severity => severity;

    public Task<bool> IsSatisfiedAsync(CancellationToken ct) => isSatisfied?.Invoke(ct) ?? Task.FromResult(false);

    public Task ApplyAsync(CancellationToken ct) => apply?.Invoke(ct) ?? Task.CompletedTask;

    public Task<StepCheck> VerifyAsync(CancellationToken ct) => verify(ct);
}

public sealed record SwitchStage(string Title, IReadOnlyList<ISwitchStep> Steps);

public sealed record SwitchPlan(Model.VpnMode Target, IReadOnlyList<SwitchStage> Stages);

public sealed record SwitchTimings
{
    public static SwitchTimings Default { get; } = new();

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Multiplies every step timeout and wait. Tests shrink it to run plans in milliseconds.</summary>
    public double Scale { get; init; } = 1.0;

    public TimeSpan ResumeGrace { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds * Scale);
}
