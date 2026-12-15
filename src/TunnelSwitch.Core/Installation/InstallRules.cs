using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.Core.Installation;

public enum InstallIssueKind
{
    /// <summary>The sign-in task couldn't be read, so its checks were skipped.</summary>
    CheckFailed,

    /// <summary>This copy runs outside Program Files, so it can't own sign-in startup.</summary>
    NotInstalledCopy,

    LogonTaskMissing,

    /// <summary>The task starts another file, passes other arguments, belongs to another account, or can't fire.</summary>
    LogonTaskOutdated,

    /// <summary>The task's DACL doesn't let the signed-in user start it, so every launch asks for elevation.</summary>
    LogonTaskNotRunnable,

    /// <summary>Sign-in startup is off, but a task still starts Tunnel Switch.</summary>
    LogonTaskUnwanted,

    /// <summary>Astrill's Run value or Tailscale's Startup shortcut is back while Tunnel Switch owns sign-in startup.</summary>
    VpnAutostartReturned,

    /// <summary>Tailscale's shortcut sits in the suppressed folder, but state.json no longer records it for uninstall.</summary>
    ShortcutBackupMissing,

    InterruptedWrite,
}

public sealed record InstallIssue(InstallIssueKind Kind, string Title, string Detail, bool CanFix = true)
{
    public bool AffectsLogonTask => Kind is InstallIssueKind.LogonTaskMissing
        or InstallIssueKind.LogonTaskOutdated
        or InstallIssueKind.LogonTaskNotRunnable;
}

public sealed record InstallReport(DateTimeOffset CheckedAt, IReadOnlyList<InstallIssue> Issues)
{
    public IReadOnlyList<InstallIssue> Fixable => Issues.Where(i => i.CanFix).ToArray();

    public bool NeedsRepair => Issues.Any(i => i.CanFix);

    public string Summary
    {
        get
        {
            var fixable = Fixable.Count;
            return fixable switch
            {
                0 when Issues.Count == 0 => "No problems found.",
                0 => "Some checks were skipped.",
                1 => "Found 1 problem.",
                _ => $"Found {fixable} problems.",
            };
        }
    }
}

public sealed record InstallFixFailure(InstallIssueKind Kind, string Message);

public sealed record InstallRepair(InstallReport Before, InstallReport After, IReadOnlyList<InstallFixFailure> Failures)
{
    public string Summary
    {
        get
        {
            var attempted = Before.Fixable;
            if (attempted.Count == 0)
            {
                return "Nothing needed fixing.";
            }

            var remaining = After.Fixable;
            var fixedCount = attempted.Count(i => remaining.All(r => r.Kind != i.Kind));
            if (remaining.Count == 0)
            {
                return fixedCount == 1 ? "Fixed 1 problem." : $"Fixed {fixedCount} problems.";
            }

            var text = fixedCount > 0
                ? $"Fixed {fixedCount} of {attempted.Count} problems."
                : attempted.Count == 1 ? "Couldn't fix the problem." : $"Couldn't fix {attempted.Count} problems.";
            return Failures.Count > 0
                ? $"{text} {string.Join(" ", Failures.Select(f => f.Message))}"
                : $"{text} Check the remaining items below.";
        }
    }
}

/// <summary>What the installation looks like right now. Gathered by <see cref="InstallationDoctor"/>.</summary>
public sealed record InstallFacts(
    string RunningFrom,
    string? InstalledExecutable,
    LogonTaskInfo Task,
    bool TaskExecutableExists,
    bool AstrillAutostartPresent,
    bool TailscaleStartupShortcutPresent,
    bool SuppressedTailscaleShortcutPresent,
    IReadOnlyList<string> InterruptedWrites,
    string? TaskReadError = null);

/// <summary>
/// Compares the installation with the saved settings. Earlier versions, an uninstall that skipped cleanup,
/// or a reset state file can each leave sign-in startup in a state the running version never revisits.
/// </summary>
public static class InstallRules
{
    public static IReadOnlyList<InstallIssue> Evaluate(InstallFacts facts, AppSettings settings, PersistedState state)
    {
        var issues = new List<InstallIssue>();
        var wanted = settings.Startup.LaunchAtLogin;
        var task = facts.Task;

        if (facts.TaskReadError is { } error)
        {
            issues.Add(new(InstallIssueKind.CheckFailed, "Couldn't read the sign-in task", error, CanFix: false));
        }
        else if (facts.InstalledExecutable is not { } expected)
        {
            if (wanted || task.Exists)
            {
                issues.Add(new(InstallIssueKind.NotInstalledCopy, "Sign-in startup can't be checked from this copy",
                    $"This copy runs from {facts.RunningFrom}. Run the copy installed under Program Files to check or repair sign-in startup.",
                    CanFix: false));
            }
        }
        else if (wanted)
        {
            AddTaskIssues(issues, task, expected, facts.TaskExecutableExists);
        }
        else if (task.Exists)
        {
            issues.Add(new(InstallIssueKind.LogonTaskUnwanted, "A sign-in task is still registered",
                "\"Start Tunnel Switch when I sign in\" is off, but a scheduled task from an earlier setup still starts it. " +
                "Fixing this removes the task and gives Astrill and Tailscale their own startup back."));
        }

        // Without a working installed copy nothing would start the VPNs at sign-in, so leave their autostart alone.
        // Before the first mode is confirmed, startup ownership is deliberately not taken over yet.
        if (wanted && facts.InstalledExecutable is not null && facts.TaskReadError is null && state.ModeSince is not null
            && (facts.AstrillAutostartPresent || facts.TailscaleStartupShortcutPresent))
        {
            var which = (facts.AstrillAutostartPresent, facts.TailscaleStartupShortcutPresent) switch
            {
                (true, true) => "Astrill and Tailscale are both set to start on their own",
                (true, false) => "Astrill is set to start on its own",
                _ => "Tailscale's Startup shortcut is back",
            };
            issues.Add(new(InstallIssueKind.VpnAutostartReturned, "VPN autostart is back",
                $"{which}, probably after an update or reinstall. They can race Tunnel Switch at sign-in. " +
                "Fixing this moves them aside again; uninstall cleanup puts them back."));
        }

        if (facts.SuppressedTailscaleShortcutPresent && !state.Backup.TailscaleShortcutSuppressed)
        {
            issues.Add(new(InstallIssueKind.ShortcutBackupMissing, "Uninstall can't restore Tailscale's Startup shortcut",
                "Tunnel Switch moved the shortcut aside earlier, but state.json no longer records it, so uninstall cleanup would leave it there."));
        }

        if (facts.InterruptedWrites.Count > 0)
        {
            var count = facts.InterruptedWrites.Count;
            issues.Add(new(InstallIssueKind.InterruptedWrite, "Leftover temporary files",
                $"{count} temporary {(count == 1 ? "file" : "files")} from an interrupted settings write {(count == 1 ? "is" : "are")} in the data folder."));
        }

        return issues;
    }

    private static void AddTaskIssues(List<InstallIssue> issues, LogonTaskInfo task, string expected, bool targetExists)
    {
        if (!task.Exists)
        {
            issues.Add(new(InstallIssueKind.LogonTaskMissing, "The sign-in task is missing",
                "\"Start Tunnel Switch when I sign in\" is on, but its scheduled task isn't registered, so Tunnel Switch won't start at sign-in " +
                "and opening it asks for administrator approval. An earlier version, an uninstall or an unfinished first run can cause this."));
            return;
        }

        var problems = new List<string>();
        if (task.Executable is not { } executable)
            problems.Add("has no program to start");
        else if (!targetExists)
            problems.Add($"starts a file that no longer exists ({executable})");
        else if (!string.Equals(executable, expected, StringComparison.OrdinalIgnoreCase))
            problems.Add($"starts another copy ({executable})");
        if (task.ActionCount > 1 || !string.Equals(task.Arguments, LogonTaskInfo.BackgroundArgument, StringComparison.Ordinal))
            problems.Add("has unexpected actions or arguments");
        if (!task.RegisteredForCurrentUser)
            problems.Add("belongs to a different Windows account");
        if (!task.HasLogonTrigger)
            problems.Add("has no sign-in trigger for your account");
        if (!task.Enabled)
            problems.Add("is disabled");

        if (problems.Count > 0)
        {
            issues.Add(new(InstallIssueKind.LogonTaskOutdated, "The sign-in task is out of date",
                $"The scheduled task {JoinList(problems)}. An earlier version or another account probably registered it."));
        }

        if (!task.CurrentUserCanRun)
        {
            issues.Add(new(InstallIssueKind.LogonTaskNotRunnable, "Opening Tunnel Switch asks for administrator approval",
                "The sign-in task doesn't allow your account to start it, so opening Tunnel Switch shows a UAC prompt instead of using the task."));
        }
    }

    private static string JoinList(IReadOnlyList<string> items) => items.Count switch
    {
        1 => items[0],
        _ => $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}",
    };
}
