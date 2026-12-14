using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace TunnelSwitch.Windows.Processes;

/// <summary>
/// Starts a program at normal integrity in the signed-in user's session, using Explorer's token and a
/// fresh environment block so the child doesn't inherit the elevated environment.
/// </summary>
public sealed class UserSessionLauncher(ILogger<UserSessionLauncher>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public async Task<int> LaunchAsync(string path, string? arguments, CancellationToken ct)
    {
        if (!Elevation.IsElevated)
        {
            using var process = Process.Start(new ProcessStartInfo(path, arguments ?? "")
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path),
            }) ?? throw new InvalidOperationException($"{Path.GetFileName(path)} didn't start.");
            return process.Id;
        }

        var shell = default(HWND);
        for (var attempt = 0; attempt < 60; attempt++)
        {
            shell = PInvoke.GetShellWindow();
            if (shell != default)
            {
                break;
            }

            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        if (shell == default)
        {
            throw new InvalidOperationException("Explorer isn't running yet, so there's no desktop session to start the app in.");
        }

        var pid = LaunchWithShellToken(shell, path, arguments);
        _logger.LogInformation("Started {File} unelevated as process {Pid}", Path.GetFileName(path), pid);
        return pid;
    }

    private static unsafe int LaunchWithShellToken(HWND shell, string path, string? arguments)
    {
        PInvoke.GetWindowThreadProcessId(shell, out var shellPid);
        var rawProcess = PInvoke.OpenProcess(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, shellPid);
        if (rawProcess.IsNull)
        {
            throw new Win32Exception();
        }

        using var shellProcess = new SafeFileHandle((nint)rawProcess.Value, ownsHandle: true);
        if (!PInvoke.OpenProcessToken(shellProcess, TOKEN_ACCESS_MASK.TOKEN_DUPLICATE, out var shellToken))
        {
            throw new Win32Exception();
        }

        using (shellToken)
        {
            const TOKEN_ACCESS_MASK access = TOKEN_ACCESS_MASK.TOKEN_QUERY
                | TOKEN_ACCESS_MASK.TOKEN_ASSIGN_PRIMARY
                | TOKEN_ACCESS_MASK.TOKEN_DUPLICATE
                | TOKEN_ACCESS_MASK.TOKEN_ADJUST_DEFAULT
                | TOKEN_ACCESS_MASK.TOKEN_ADJUST_SESSIONID;
            if (!PInvoke.DuplicateTokenEx(shellToken, access, null, SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation,
                    TOKEN_TYPE.TokenPrimary, out var primaryToken))
            {
                throw new Win32Exception();
            }

            using (primaryToken)
            {
                if (!PInvoke.CreateEnvironmentBlock(out var environment, primaryToken, false))
                {
                    throw new Win32Exception();
                }

                try
                {
                    var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
                    var commandLine = arguments is null ? $"\"{path}\"" : $"\"{path}\" {arguments}";
                    Span<char> buffer = (commandLine + '\0').ToCharArray();
                    if (!PInvoke.CreateProcessWithToken(primaryToken, default, path, ref buffer,
                            PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT, environment, Path.GetDirectoryName(path),
                            in startup, out var info))
                    {
                        throw new Win32Exception();
                    }

                    PInvoke.CloseHandle(info.hThread);
                    PInvoke.CloseHandle(info.hProcess);
                    return (int)info.dwProcessId;
                }
                finally
                {
                    PInvoke.DestroyEnvironmentBlock(environment);
                }
            }
        }
    }
}
