using TunnelSwitch.Core.Installation;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Settings;
using static TunnelSwitch.Core.Tests.InstallRulesTests;

namespace TunnelSwitch.Core.Tests;

public class InstallationDoctorTests
{
    private sealed class FakeLogonTask : ILogonTask
    {
        public LogonTaskInfo Info { get; set; } = LogonTaskInfo.Missing;
        public Exception? DescribeError { get; set; }
        public Exception? InstallError { get; set; }
        public List<string> Calls { get; } = [];

        public LogonTaskInfo Describe() => DescribeError is { } error ? throw error : Info;

        public void Install(string processPath)
        {
            Calls.Add($"install:{processPath}");
            if (InstallError is { } error) throw error;
            Info = HealthyTask with { Executable = processPath };
        }

        public void Uninstall()
        {
            Calls.Add("uninstall");
            Info = LogonTaskInfo.Missing;
        }
    }

    private sealed class FakeEnvironment : IInstallEnvironment
    {
        public string RunningFrom => @"C:\Program Files\TunnelSwitch\current";
        public string? InstalledExecutable { get; set; } = Exe;
        public bool AstrillAutostart { get; set; }
        public bool TailscaleShortcut { get; set; }
        public bool SuppressedShortcut { get; set; }
        public List<string> Interrupted { get; } = [];

        public bool FileExists(string path) => string.Equals(path, Exe, StringComparison.OrdinalIgnoreCase);
        public bool AstrillAutostartPresent() => AstrillAutostart;
        public bool TailscaleStartupShortcutPresent() => TailscaleShortcut;
        public bool SuppressedTailscaleShortcutPresent() => SuppressedShortcut;
        public IReadOnlyList<string> FindInterruptedWrites() => Interrupted.ToArray();
        public void DeleteInterruptedWrite(string path) => Interrupted.Remove(path);
    }

    // Mirrors StartupOwnership: enforcing moves both autostarts aside, and restoring only brings back what state.json records.
    private sealed class FakeOwnership(FakeEnvironment environment, IStateFile state) : IStartupOwnership
    {
        public List<string> Calls { get; } = [];

        public Task EnforceAsync(VpnMode desired, CancellationToken ct)
        {
            Calls.Add($"enforce:{desired}");
            environment.AstrillAutostart = false;
            if (environment.TailscaleShortcut)
            {
                environment.TailscaleShortcut = false;
                environment.SuppressedShortcut = true;
                state.Update(s => s with { Backup = s.Backup with { TailscaleShortcutSuppressed = true } });
            }

            return Task.CompletedTask;
        }

        public Task RestoreAsync(CancellationToken ct)
        {
            Calls.Add("restore");
            if (state.Current.Backup.TailscaleShortcutSuppressed && environment.SuppressedShortcut)
            {
                environment.SuppressedShortcut = false;
                environment.TailscaleShortcut = true;
            }

            state.Update(s => s with { Backup = new StartupBackup() });
            return Task.CompletedTask;
        }
    }

    private sealed class Setup
    {
        public FakeLogonTask Task { get; } = new();
        public FakeEnvironment Environment { get; } = new();
        public FakeOwnership Ownership { get; }
        public SettingsStore Settings { get; } = new(null);
        public StateFile State { get; } = new(null);
        public InstallationDoctor Doctor { get; }

        public Setup(bool launchAtLogin = true)
        {
            Ownership = new FakeOwnership(Environment, State);
            Settings.Save(new AppSettings { Startup = new StartupSettings { LaunchAtLogin = launchAtLogin } });
            State.Update(_ => Adopted);
            Doctor = new InstallationDoctor(Task, Ownership, Settings, State, Environment, TimeProvider.System);
        }
    }

    [Fact]
    public async Task Repair_registers_a_missing_task_and_takes_back_vpn_autostart()
    {
        var setup = new Setup();
        setup.Environment.AstrillAutostart = true;

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Equal([InstallIssueKind.LogonTaskMissing, InstallIssueKind.VpnAutostartReturned], repair.Before.Issues.Select(i => i.Kind));
        Assert.Equal([$"install:{Exe}"], setup.Task.Calls);
        Assert.Equal(["enforce:Astrill"], setup.Ownership.Calls);
        Assert.Empty(repair.After.Issues);
        Assert.Empty(repair.Failures);
        Assert.Equal("Fixed 2 problems.", repair.Summary);
    }

    [Fact]
    public async Task One_registration_covers_every_task_problem()
    {
        var setup = new Setup();
        setup.Task.Info = HealthyTask with { Executable = @"C:\Program Files\Old\TunnelSwitch.exe", CurrentUserCanRun = false };

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Equal([InstallIssueKind.LogonTaskOutdated, InstallIssueKind.LogonTaskNotRunnable], repair.Before.Issues.Select(i => i.Kind));
        Assert.Equal([$"install:{Exe}"], setup.Task.Calls);
        Assert.Empty(repair.After.Issues);
    }

    [Fact]
    public async Task A_leftover_task_is_removed_and_vpn_startup_restored_when_sign_in_startup_is_off()
    {
        var setup = new Setup(launchAtLogin: false);
        setup.Task.Info = HealthyTask;

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Equal(["uninstall"], setup.Task.Calls);
        Assert.Equal(["restore"], setup.Ownership.Calls);
        Assert.Empty(repair.After.Issues);
    }

    [Fact]
    public async Task Removing_a_leftover_task_restores_a_shortcut_that_state_json_forgot()
    {
        var setup = new Setup(launchAtLogin: false);
        setup.Task.Info = HealthyTask;
        setup.Environment.SuppressedShortcut = true;

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Equal([InstallIssueKind.LogonTaskUnwanted, InstallIssueKind.ShortcutBackupMissing], repair.Before.Issues.Select(i => i.Kind));
        Assert.True(setup.Environment.TailscaleShortcut);
        Assert.False(setup.Environment.SuppressedShortcut);
        Assert.Empty(repair.After.Issues);
    }

    [Fact]
    public async Task Taking_back_a_returned_tailscale_shortcut_records_it_for_uninstall()
    {
        var setup = new Setup();
        setup.Task.Info = HealthyTask;
        setup.Environment.TailscaleShortcut = true;

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Equal(["enforce:Astrill"], setup.Ownership.Calls);
        Assert.True(setup.State.Current.Backup.TailscaleShortcutSuppressed);
        Assert.Empty(repair.After.Issues);
    }

    [Fact]
    public async Task A_failed_task_repair_leaves_vpn_autostart_in_place_and_says_why()
    {
        var setup = new Setup();
        setup.Environment.AstrillAutostart = true;
        setup.Task.InstallError = new UnauthorizedAccessException("Access is denied.");

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Empty(setup.Ownership.Calls);
        Assert.True(setup.Environment.AstrillAutostart);
        Assert.Equal([InstallIssueKind.LogonTaskMissing, InstallIssueKind.VpnAutostartReturned], repair.After.Issues.Select(i => i.Kind));
        Assert.Equal([InstallIssueKind.LogonTaskMissing, InstallIssueKind.VpnAutostartReturned], repair.Failures.Select(f => f.Kind));
        Assert.StartsWith("Couldn't fix 2 problems. Access is denied.", repair.Summary);
    }

    [Fact]
    public async Task A_forgotten_shortcut_backup_and_interrupted_writes_are_repaired()
    {
        var setup = new Setup();
        setup.Task.Info = HealthyTask;
        setup.Environment.SuppressedShortcut = true;
        setup.Environment.Interrupted.AddRange([@"C:\ProgramData\TunnelSwitch\settings.json.tmp", @"C:\ProgramData\TunnelSwitch\state.json.tmp"]);

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.True(setup.State.Current.Backup.TailscaleShortcutSuppressed);
        Assert.Empty(setup.Environment.Interrupted);
        Assert.Empty(repair.After.Issues);
        Assert.Empty(setup.Task.Calls);
    }

    [Fact]
    public async Task A_development_copy_changes_nothing()
    {
        var setup = new Setup();
        setup.Environment.InstalledExecutable = null;
        setup.Environment.AstrillAutostart = true;

        var repair = await setup.Doctor.RepairAsync(CancellationToken.None);

        Assert.Empty(setup.Task.Calls);
        Assert.Empty(setup.Ownership.Calls);
        Assert.Equal("Nothing needed fixing.", repair.Summary);
        Assert.Equal(InstallIssueKind.NotInstalledCopy, Assert.Single(repair.After.Issues).Kind);
    }

    [Fact]
    public void An_unreadable_task_is_reported_instead_of_thrown()
    {
        var setup = new Setup();
        setup.Task.DescribeError = new UnauthorizedAccessException("Access is denied.");
        InstallReport? raised = null;
        setup.Doctor.Checked += (_, report) => raised = report;

        var report = setup.Doctor.Inspect();

        var issue = Assert.Single(report.Issues);
        Assert.Equal(InstallIssueKind.CheckFailed, issue.Kind);
        Assert.Same(report, raised);
        Assert.Same(report, setup.Doctor.Last);
    }
}
