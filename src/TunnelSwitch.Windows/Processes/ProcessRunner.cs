using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.Windows.Processes;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Succeeded => ExitCode == 0;

    public string Message => (StdErr.Trim().Length > 0 ? StdErr : StdOut).Trim();
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct);
}

public sealed class ProcessRunner(ILogger<ProcessRunner>? logger = null) : IProcessRunner
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;
    private enum Command { Other, Status, Up, Down, Set, Create, Delete }

    public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        // Arguments and output can include node addresses, account info and credentials.
        var command = arguments.FirstOrDefault()?.ToLowerInvariant() switch
        {
            "status" => Command.Status, "up" => Command.Up, "down" => Command.Down, "set" => Command.Set,
            "create" => Command.Create, "delete" => Command.Delete,
            _ => Command.Other,
        };
        var file = Path.GetFileName(fileName);
        var start = Stopwatch.GetTimestamp();
        _logger.LogDebug("{Event} {File} {Command}, timeout={TimeoutMs} ms",
            TraceKind.ProcessStarted, file, command, timeout.TotalMilliseconds);
        try
        {
            var result = await RunCoreAsync(fileName, arguments, timeout, ct).ConfigureAwait(false);
            _logger.LogDebug("{Event} {File} {Command} in {ElapsedMs:0.0} ms, exit={ExitCode}, stdout={OutputChars} chars, stderr={ErrorChars} chars",
                TraceKind.ProcessFinished, file, command, Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                result.ExitCode, result.StdOut.Length, result.StdErr.Length);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{Event} {File} {Command} failed in {ElapsedMs:0.0} ms, timeout={TimedOut}, cancelled={Cancelled}",
                TraceKind.ProcessFinished, file, command, Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                ex is TimeoutException, ex is OperationCanceledException);
            throw;
        }
    }

    private static async Task<ProcessResult> RunCoreAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(fileName)} didn't finish within {timeout.TotalSeconds:0} s.");
        }

        return new ProcessResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }
}
