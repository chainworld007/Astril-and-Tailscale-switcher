using TunnelSwitch.Core.Installation;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.Core.Tests;

public class InstallRulesTests
{
    internal const string Exe = @"C:\Program Files\TunnelSwitch\current\TunnelSwitch.exe";

    internal static readonly LogonTaskInfo HealthyTask = new(
        Exists: true, Enabled: true, Executable: Exe, Arguments: LogonTaskInfo.BackgroundArgument, ActionCount: 1,
        RegisteredForCurrentUser: true, HasLogonTrigger: true, CurrentUserCanRun: true);

    internal static readonly PersistedState Adopted = new() { DesiredMode = VpnMode.Astrill, ModeSince = DateTimeOffset.UnixEpoch };

    private static InstallFacts Facts(
        LogonTaskInfo? task = null,
        string? installed = Exe,
        bool targetExists = true,
        bool astrill = false,
        bool tailscale = false,
        bool suppressed = false,
        string[]? interrupted = null,
        string? readError = null) =>
        new(@"C:\Program Files\TunnelSwitch\current", installed, task ?? HealthyTask, targetExists,
            astrill, tailscale, suppressed, interrupted ?? [], readError);

    private static IReadOnlyList<InstallIssue> Evaluate(InstallFacts facts, AppSettings? settings = null, PersistedState? state = null) =>
        InstallRules.Evaluate(facts, settings ?? new AppSettings(), state ?? Adopted);

    private static IReadOnlyList<InstallIssueKind> Kinds(InstallFacts facts, AppSettings? settings = null, PersistedState? state = null) =>
        Evaluate(facts, settings, state).Select(i => i.Kind).ToArray();

    private static AppSettings LaunchAtLogin(bool on) => new() { Startup = new StartupSettings { LaunchAtLogin = on } };

    [Fact]
    public void Healthy_installation_has_nothing_to_report()
    {
        var report = new InstallReport(DateTimeOffset.UnixEpoch, Evaluate(Facts()));

        Assert.Empty(report.Issues);
        Assert.False(report.NeedsRepair);
        Assert.Equal("No problems found.", report.Summary);
    }

    [Fact]
    public void Sign_in_startup_without_a_task_is_reported_as_missing()
    {
        var issue = Assert.Single(Evaluate(Facts(LogonTaskInfo.Missing)));

        Assert.Equal(InstallIssueKind.LogonTaskMissing, issue.Kind);
        Assert.True(issue.CanFix);
        Assert.True(issue.AffectsLogonTask);
    }

    public static TheoryData<LogonTaskInfo, bool, string> OutdatedTasks => new()
    {
        { HealthyTask, false, $"starts a file that no longer exists ({Exe})" },
        { HealthyTask with { Executable = @"C:\Program Files\Old\TunnelSwitch.exe" }, true, @"starts another copy (C:\Program Files\Old\TunnelSwitch.exe)" },
        { HealthyTask with { Executable = null, ActionCount = 0 }, false, "has no program to start" },
        { HealthyTask with { Arguments = "--first-run" }, true, "has unexpected actions or arguments" },
        { HealthyTask with { ActionCount = 2 }, true, "has unexpected actions or arguments" },
        { HealthyTask with { RegisteredForCurrentUser = false }, true, "belongs to a different Windows account" },
        { HealthyTask with { HasLogonTrigger = false }, true, "has no sign-in trigger for your account" },
        { HealthyTask with { Enabled = false }, true, "is disabled" },
    };

    [Theory]
    [MemberData(nameof(OutdatedTasks))]
    public void A_task_from_an_earlier_setup_is_out_of_date(LogonTaskInfo task, bool targetExists, string reason)
    {
        var issue = Assert.Single(Evaluate(Facts(task, targetExists: targetExists)));

        Assert.Equal(InstallIssueKind.LogonTaskOutdated, issue.Kind);
        Assert.Contains(reason, issue.Detail);
    }

    [Fact]
    public void Several_task_problems_are_listed_in_one_issue()
    {
        var issue = Assert.Single(Evaluate(Facts(HealthyTask with { Arguments = "", Enabled = false })));

        Assert.Contains("has unexpected actions or arguments and is disabled", issue.Detail);
    }

    [Fact]
    public void A_task_the_user_cannot_start_is_reported_separately()
    {
        Assert.Equal([InstallIssueKind.LogonTaskNotRunnable], Kinds(Facts(HealthyTask with { CurrentUserCanRun = false })));
        Assert.Equal([InstallIssueKind.LogonTaskOutdated, InstallIssueKind.LogonTaskNotRunnable],
            Kinds(Facts(HealthyTask with { Enabled = false, CurrentUserCanRun = false })));
    }

    [Fact]
    public void A_task_left_behind_after_turning_sign_in_startup_off_is_unwanted()
    {
        Assert.Equal([InstallIssueKind.LogonTaskUnwanted], Kinds(Facts(), LaunchAtLogin(false)));
        Assert.Empty(Kinds(Facts(LogonTaskInfo.Missing), LaunchAtLogin(false)));
    }

    [Fact]
    public void A_development_copy_only_explains_that_it_cannot_check_startup()
    {
        var issue = Assert.Single(Evaluate(Facts(LogonTaskInfo.Missing, installed: null, astrill: true, tailscale: true)));

        Assert.Equal(InstallIssueKind.NotInstalledCopy, issue.Kind);
        Assert.False(issue.CanFix);
        Assert.Equal("Some checks were skipped.", new InstallReport(DateTimeOffset.UnixEpoch, [issue]).Summary);
        Assert.Empty(Kinds(Facts(LogonTaskInfo.Missing, installed: null), LaunchAtLogin(false)));
    }

    [Theory]
    [InlineData(true, false, "Astrill is set to start on its own")]
    [InlineData(false, true, "Tailscale's Startup shortcut is back")]
    [InlineData(true, true, "Astrill and Tailscale are both set to start on their own")]
    public void Returned_vpn_autostart_is_reported_while_tunnel_switch_owns_sign_in(bool astrill, bool tailscale, string text)
    {
        var issue = Assert.Single(Evaluate(Facts(astrill: astrill, tailscale: tailscale)));

        Assert.Equal(InstallIssueKind.VpnAutostartReturned, issue.Kind);
        Assert.StartsWith(text, issue.Detail);
    }

    [Fact]
    public void Vpn_autostart_is_left_alone_before_a_mode_is_confirmed_or_without_sign_in_startup()
    {
        Assert.Empty(Kinds(Facts(astrill: true), state: new PersistedState()));
        Assert.Empty(Kinds(Facts(LogonTaskInfo.Missing, astrill: true), LaunchAtLogin(false)));
    }

    [Fact]
    public void A_suppressed_shortcut_that_state_json_forgot_is_reported()
    {
        Assert.Equal([InstallIssueKind.ShortcutBackupMissing], Kinds(Facts(suppressed: true)));

        var recorded = Adopted with { Backup = new StartupBackup { TailscaleShortcutSuppressed = true } };
        Assert.Empty(Kinds(Facts(suppressed: true), state: recorded));
    }

    [Fact]
    public void Interrupted_writes_are_counted()
    {
        var issue = Assert.Single(Evaluate(Facts(interrupted: [@"C:\ProgramData\TunnelSwitch\settings.json.tmp", @"C:\ProgramData\TunnelSwitch\state.json.tmp"])));

        Assert.Equal(InstallIssueKind.InterruptedWrite, issue.Kind);
        Assert.StartsWith("2 temporary files", issue.Detail);
    }

    [Fact]
    public void An_unreadable_task_skips_the_checks_that_depend_on_it()
    {
        var issue = Assert.Single(Evaluate(Facts(LogonTaskInfo.Missing, astrill: true, readError: "Access is denied.")));

        Assert.Equal(InstallIssueKind.CheckFailed, issue.Kind);
        Assert.Equal("Access is denied.", issue.Detail);
        Assert.False(issue.CanFix);
    }

    [Fact]
    public void Repair_summary_counts_fixed_and_remaining_problems()
    {
        var missing = new InstallIssue(InstallIssueKind.LogonTaskMissing, "t", "d");
        var autostart = new InstallIssue(InstallIssueKind.VpnAutostartReturned, "t", "d");
        InstallReport Report(params InstallIssue[] issues) => new(DateTimeOffset.UnixEpoch, issues);

        Assert.Equal("Nothing needed fixing.", new InstallRepair(Report(), Report(), []).Summary);
        Assert.Equal("Fixed 2 problems.", new InstallRepair(Report(missing, autostart), Report(), []).Summary);
        Assert.Equal("Fixed 1 of 2 problems. Access is denied.",
            new InstallRepair(Report(missing, autostart), Report(missing), [new(InstallIssueKind.LogonTaskMissing, "Access is denied.")]).Summary);
        Assert.Equal("Couldn't fix the problem. Check the remaining items below.",
            new InstallRepair(Report(missing), Report(missing), []).Summary);
    }
}
