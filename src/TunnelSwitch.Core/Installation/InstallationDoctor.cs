using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.Core.Installation;

/// <summary>
/// Finds and repairs setup that earlier versions left behind: the sign-in task, VPN autostart that
/// returned, and startup backups that state.json no longer records. Repairs reuse the same operations
/// as the settings page and logon startup, so they never do more than turning sign-in startup on or off.
/// </summary>
public sealed class InstallationDoctor(
    ILogonTask task,
    IStartupOwnership ownership,
    ISettingsStore settings,
    IStateFile stateFile,
    IInstallEnvironment environment,
    TimeProvider time,
    ILogger<InstallationDoctor>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private readonly SemaphoreSlim _repair = new(1, 1);
    private InstallReport? _last;

    /// <summary>Raised after every check, including the ones before and after a repair.</summary>
    public event EventHandler<InstallReport>? Checked;

    public InstallReport? Last => Volatile.Read(ref _last);

    public InstallReport Inspect()
    {
        var facts = Gather();
        var report = new InstallReport(time.GetUtcNow(), InstallRules.Evaluate(facts, settings.Current, stateFile.Current));
        _logger.Log(report.NeedsRepair ? LogLevel.Warning : LogLevel.Information,
            "{Event} {IssueCount} issues, {FixableCount} fixable", TraceKind.InstallCheck, report.Issues.Count, report.Fixable.Count);
        foreach (var issue in report.Issues)
        {
            _logger.LogInformation("{Event} {Issue}, fixable={Fixable}. {Detail}", TraceKind.InstallCheck, issue.Kind, issue.CanFix, issue.Detail);
        }

        Volatile.Write(ref _last, report);
        Checked?.Invoke(this, report);
        return report;
    }

    public async Task<InstallRepair> RepairAsync(CancellationToken ct)
    {
        await _repair.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var before = Inspect();
            var failures = new List<InstallFixFailure>();
            var taskRepaired = false;
            var taskFailed = false;

            foreach (var issue in before.Fixable.OrderBy(i => RepairOrder(i.Kind)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    switch (issue.Kind)
                    {
                        case InstallIssueKind.LogonTaskMissing or InstallIssueKind.LogonTaskOutdated or InstallIssueKind.LogonTaskNotRunnable:
                            // One registration replaces the whole task, so it covers every task issue at once.
                            if (taskRepaired || taskFailed) continue;
                            task.Install(environment.InstalledExecutable
                                ?? throw new InvalidOperationException("This copy isn't installed under Program Files."));
                            taskRepaired = true;
                            break;
                        case InstallIssueKind.LogonTaskUnwanted:
                            task.Uninstall();
                            await ownership.RestoreAsync(ct).ConfigureAwait(false);
                            break;
                        case InstallIssueKind.VpnAutostartReturned:
                            if (taskFailed)
                            {
                                failures.Add(new(issue.Kind,
                                    "Left Astrill's and Tailscale's own startup in place because the sign-in task couldn't be repaired."));
                                continue;
                            }

                            await ownership.EnforceAsync(stateFile.Current.DesiredMode, ct).ConfigureAwait(false);
                            break;
                        case InstallIssueKind.ShortcutBackupMissing:
                            stateFile.Update(s => s with { Backup = s.Backup with { TailscaleShortcutSuppressed = true } });
                            break;
                        case InstallIssueKind.InterruptedWrite:
                            foreach (var file in environment.FindInterruptedWrites())
                            {
                                environment.DeleteInterruptedWrite(file);
                            }

                            break;
                        default:
                            continue;
                    }

                    _logger.LogInformation("{Event} {Issue} fixed", TraceKind.InstallRepair, issue.Kind);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    taskFailed |= issue.AffectsLogonTask;
                    _logger.LogWarning(ex, "{Event} {Issue} could not be fixed", TraceKind.InstallRepair, issue.Kind);
                    failures.Add(new(issue.Kind, ex.Message));
                }
            }

            var after = Inspect();
            return new InstallRepair(before, after, failures);
        }
        finally
        {
            _repair.Release();
        }
    }

    // Record backups before anything restores from them, and repair the task before taking back VPN autostart,
    // so a failed task repair never leaves nothing to start the VPNs at sign-in.
    private static int RepairOrder(InstallIssueKind kind) => kind switch
    {
        InstallIssueKind.ShortcutBackupMissing => 0,
        InstallIssueKind.InterruptedWrite => 1,
        InstallIssueKind.LogonTaskMissing or InstallIssueKind.LogonTaskOutdated or InstallIssueKind.LogonTaskNotRunnable => 2,
        InstallIssueKind.LogonTaskUnwanted => 3,
        _ => 4,
    };

    private InstallFacts Gather()
    {
        LogonTaskInfo info;
        string? error = null;
        try
        {
            info = task.Describe();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Event} couldn't read the sign-in task", TraceKind.InstallCheck);
            info = LogonTaskInfo.Missing;
            error = ex.Message;
        }

        var installed = environment.InstalledExecutable;
        var targetExists = info.Executable is { } executable && environment.FileExists(executable);
        _logger.LogDebug("{Event} installed copy={Installed}, task exists={TaskExists}, enabled={TaskEnabled}, target exists={TargetExists}, " +
            "target matches={TargetMatches}, actions={ActionCount}, current user={CurrentUser}, logon trigger={LogonTrigger}, runnable={Runnable}",
            TraceKind.InstallCheck, installed is not null, info.Exists, info.Enabled, targetExists,
            installed is not null && string.Equals(info.Executable, installed, StringComparison.OrdinalIgnoreCase),
            info.ActionCount, info.RegisteredForCurrentUser, info.HasLogonTrigger, info.CurrentUserCanRun);

        return new InstallFacts(
            environment.RunningFrom,
            installed,
            info,
            targetExists,
            environment.AstrillAutostartPresent(),
            environment.TailscaleStartupShortcutPresent(),
            environment.SuppressedTailscaleShortcutPresent(),
            environment.FindInterruptedWrites(),
            error);
    }
}
