using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ExecAction = Microsoft.Win32.TaskScheduler.ExecAction;
using LogonTrigger = Microsoft.Win32.TaskScheduler.LogonTrigger;
using TaskCreation = Microsoft.Win32.TaskScheduler.TaskCreation;
using TaskInstancesPolicy = Microsoft.Win32.TaskScheduler.TaskInstancesPolicy;
using TaskLogonType = Microsoft.Win32.TaskScheduler.TaskLogonType;
using TaskRunLevel = Microsoft.Win32.TaskScheduler.TaskRunLevel;
using TaskService = Microsoft.Win32.TaskScheduler.TaskService;

namespace TunnelSwitch.Windows.Startup;

/// <summary>
/// The logon task that starts Tunnel Switch elevated without a UAC prompt. Its DACL grants the
/// signed-in user Execute so an unelevated launch can start it; it takes no arguments.
/// </summary>
public sealed class ScheduledTaskManager(ILogger<ScheduledTaskManager>? logger = null)
{
    public const string TaskName = "TunnelSwitch";

    /// <summary>Fixed in the task definition so a sign-in start stays in the tray; callers can't add arguments.</summary>
    public const string BackgroundArgument = "--background";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public bool Exists()
    {
        using var service = new TaskService();
        using var task = service.GetTask(TaskName);
        return task is not null;
    }

    public void Install(string processPath)
    {
        var target = ResolveTaskTarget(processPath, File.Exists);
        KnownPaths.RequireInstalledExecutable(target);

        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.Name;
        var sid = identity.User?.Value ?? throw new InvalidOperationException("The current user has no SID.");

        using var service = new TaskService();
        var definition = service.NewTask();
        definition.RegistrationInfo.Description = "Starts Tunnel Switch with administrator rights when you sign in.";
        definition.RegistrationInfo.Author = "Tunnel Switch";
        definition.Principal.UserId = user;
        definition.Principal.LogonType = TaskLogonType.InteractiveToken;
        definition.Principal.RunLevel = TaskRunLevel.Highest;
        definition.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.Priority = ProcessPriorityClass.Normal;
        definition.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        definition.Triggers.Add(new LogonTrigger { UserId = user });
        definition.Actions.Add(new ExecAction(target, BackgroundArgument, Path.GetDirectoryName(target)));

        using var task = service.RootFolder.RegisterTaskDefinition(
            TaskName, definition, TaskCreation.CreateOrUpdate, user, null, TaskLogonType.InteractiveToken);
        var sddl = task.GetSecurityDescriptorSddlForm();
        var updated = GrantExecute(sddl, sid);
        if (updated != sddl)
        {
            task.SetSecurityDescriptorSddlForm(updated);
        }

        _logger.LogInformation("Registered logon task {Task} for {Target}", TaskName, target);
    }

    public void Uninstall()
    {
        using var service = new TaskService();
        service.RootFolder.DeleteTask(TaskName, exceptionOnNotExists: false);
    }

    /// <summary>Starts the elevated instance from an unelevated process. Returns false when the task is missing or access is denied.</summary>
    public bool TryRun()
    {
        try
        {
            using var service = new TaskService();
            using var task = service.GetTask(TaskName);
            if (task is null)
            {
                return false;
            }

            task.Run();
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Not allowed to run the logon task unelevated");
            return false;
        }
    }

    /// <summary>
    /// Under Velopack the install root holds a short-lived stub and the real exe lives in <c>current\</c>.
    /// The task must point at the real exe so "ignore new instances" sees the running app.
    /// </summary>
    public static string ResolveTaskTarget(string processPath, Func<string, bool> fileExists)
    {
        var directory = Path.GetDirectoryName(processPath) ?? "";
        if (string.Equals(Path.GetFileName(directory), "current", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        var current = Path.Combine(directory, "current", Path.GetFileName(processPath));
        return fileExists(current) ? current : processPath;
    }

    public static string GrantExecute(string sddl, string sid)
    {
        var ace = $"(A;;FRFX;;;{sid})";
        if (sddl.Contains(ace, StringComparison.OrdinalIgnoreCase))
        {
            return sddl;
        }

        var dacl = sddl.IndexOf("D:", StringComparison.Ordinal);
        if (dacl < 0)
        {
            return sddl + "D:" + ace;
        }

        var firstAce = sddl.IndexOf('(', dacl);
        var nextSection = sddl.IndexOf("S:", dacl, StringComparison.Ordinal);
        var insertAt = firstAce >= 0 && (nextSection < 0 || firstAce < nextSection)
            ? firstAce
            : nextSection >= 0 ? nextSection : sddl.Length;
        return sddl.Insert(insertAt, ace);
    }
}
