using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Ports;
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
public sealed class ScheduledTaskManager(ILogger<ScheduledTaskManager>? logger = null) : ILogonTask
{
    public const string TaskName = "TunnelSwitch";

    /// <summary>Fixed in the task definition so a sign-in start stays in the tray; callers can't add arguments.</summary>
    public const string BackgroundArgument = LogonTaskInfo.BackgroundArgument;

    // FILE_GENERIC_READ | FILE_GENERIC_EXECUTE. Windows renders it as 0x1200a9 rather than FRFX.
    private const int ReadAndExecute = 0x1200A9;
    private const int GenericAll = 0x10000000;
    private const int GenericExecute = 0x20000000;
    private const int GenericRead = unchecked((int)0x80000000);

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public bool Exists()
    {
        using var service = new TaskService();
        using var task = service.GetTask(TaskName);
        return task is not null;
    }

    /// <summary>Reads the registered task. Needs administrator rights to see a task the user can't read.</summary>
    public LogonTaskInfo Describe()
    {
        using var service = new TaskService();
        using var task = service.GetTask(TaskName);
        if (task is null)
        {
            return LogonTaskInfo.Missing;
        }

        var sid = Elevation.CurrentUserSid;
        var definition = task.Definition;
        var action = definition.Actions.OfType<ExecAction>().FirstOrDefault();
        var hasLogonTrigger = definition.Triggers.OfType<LogonTrigger>()
            .Any(t => t.Enabled && (string.IsNullOrWhiteSpace(t.UserId) || ToSid(t.UserId) == sid));

        return new LogonTaskInfo(
            Exists: true,
            Enabled: task.Enabled,
            Executable: NormalizeExecutable(action?.Path),
            Arguments: action?.Arguments?.Trim(),
            ActionCount: definition.Actions.Count,
            RegisteredForCurrentUser: ToSid(definition.Principal.UserId) == sid,
            HasLogonTrigger: hasLogonTrigger,
            CurrentUserCanRun: HasRunAccess(task.GetSecurityDescriptorSddlForm(), sid));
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
        // Compare the parsed DACL: the SDDL Windows returns spells this ACE as 0x1200a9, not FRFX.
        var ace = $"(A;;FRFX;;;{sid})";
        if (HasRunAccess(sddl, sid) || sddl.Contains(ace, StringComparison.OrdinalIgnoreCase))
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

    /// <summary>
    /// Whether the DACL explicitly allows <paramref name="sid"/> to read and run the task. A missing or
    /// unparsable DACL counts as no, because only an explicit grant is known to work for an unelevated user.
    /// </summary>
    public static bool HasRunAccess(string? sddl, string sid)
    {
        if (string.IsNullOrWhiteSpace(sddl))
        {
            return false;
        }

        RawSecurityDescriptor descriptor;
        try
        {
            descriptor = new RawSecurityDescriptor(sddl);
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (descriptor.DiscretionaryAcl is not { } dacl)
        {
            return false;
        }

        var user = new SecurityIdentifier(sid);
        var granted = 0;
        foreach (var entry in dacl)
        {
            if (entry is not CommonAce ace || ace.SecurityIdentifier != user || ace.AceFlags.HasFlag(AceFlags.InheritOnly))
            {
                continue;
            }

            if (ace.AceQualifier == AceQualifier.AccessDenied && (ace.AccessMask & (ReadAndExecute | GenericAll | GenericRead | GenericExecute)) != 0)
            {
                return false;
            }

            if (ace.AceQualifier == AceQualifier.AccessAllowed)
            {
                granted |= ace.AccessMask;
            }
        }

        return (granted & ReadAndExecute) == ReadAndExecute
            || (granted & GenericAll) != 0
            || ((granted & GenericRead) != 0 && (granted & GenericExecute) != 0);
    }

    private static string? NormalizeExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        try
        {
            return Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return expanded;
        }
    }

    private static string? ToSid(string? account)
    {
        if (string.IsNullOrWhiteSpace(account))
        {
            return null;
        }

        try
        {
            return new SecurityIdentifier(account).Value;
        }
        catch (ArgumentException)
        {
        }

        try
        {
            return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch (SystemException)
        {
            // IdentityNotMappedException, or a domain account that can't be resolved offline.
            return null;
        }
    }
}
