using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Tailscale;
using TunnelSwitch.Windows.Processes;
using TunnelSwitch.Windows.Security;

namespace TunnelSwitch.Windows.Tailscale;

/// <summary>
/// Drives Tailscale through tailscale.exe. Status could later come from the LocalAPI pipe instead of a
/// process per poll; that depends on Phase 0 experiment E4.
/// </summary>
public sealed class TailscaleCliClient(
    IProcessRunner runner,
    IExecutableVerifier verifier,
    UserSessionLauncher launcher,
    ILogger<TailscaleCliClient>? logger = null) : ITailscaleClient
{
    private const string TrayProcessName = "tailscale-ipn";

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public bool IsInstalled => File.Exists(KnownPaths.TailscaleCli);

    public async Task<TailscaleStatus> GetStatusAsync(CancellationToken ct)
    {
        var result = await RunAsync(TimeSpan.FromSeconds(10), ct, "status", "--json").ConfigureAwait(false);
        var json = result.StdOut.TrimStart();
        if (!json.StartsWith('{'))
        {
            throw new InvalidOperationException($"tailscale status failed: {result.Message}");
        }

        return TailscaleStatusParser.Parse(json);
    }

    public async Task UpAsync(CancellationToken ct) =>
        EnsureSucceeded(await RunAsync(TimeSpan.FromSeconds(30), ct, "up", "--timeout=25s").ConfigureAwait(false), "up");

    public async Task DownAsync(CancellationToken ct) =>
        EnsureSucceeded(await RunAsync(TimeSpan.FromSeconds(10), ct, "down").ConfigureAwait(false), "down");

    public async Task SetExitNodeAsync(string? ip, bool allowLanAccess, CancellationToken ct)
    {
        var lan = (ip is not null && allowLanAccess) ? "true" : "false";
        var result = await RunAsync(TimeSpan.FromSeconds(10), ct,
            "set", $"--exit-node={ip ?? ""}", $"--exit-node-allow-lan-access={lan}").ConfigureAwait(false);
        EnsureSucceeded(result, "set --exit-node");
    }

    public bool IsTrayAppRunning()
    {
        var processes = Process.GetProcessesByName(TrayProcessName);
        foreach (var process in processes)
        {
            process.Dispose();
        }

        return processes.Length > 0;
    }

    public async Task StartTrayAppAsync(CancellationToken ct)
    {
        verifier.EnsureTrusted(KnownPaths.TailscaleTray, Publishers.Tailscale);
        await launcher.LaunchAsync(KnownPaths.TailscaleTray, null, ct).ConfigureAwait(false);
    }

    public async Task CloseTrayAppAsync(CancellationToken ct)
    {
        foreach (var process in Process.GetProcessesByName(TrayProcessName))
        {
            using (process)
            {
                try
                {
                    if (!string.Equals(process.MainModule?.FileName, KnownPaths.TailscaleTray, StringComparison.OrdinalIgnoreCase))
                        continue;
                    process.Kill();
                    await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private Task<ProcessResult> RunAsync(TimeSpan timeout, CancellationToken ct, params string[] arguments)
    {
        verifier.EnsureTrusted(KnownPaths.TailscaleCli, Publishers.Tailscale);
        return runner.RunAsync(KnownPaths.TailscaleCli, arguments, timeout, ct);
    }

    private void EnsureSucceeded(ProcessResult result, string command)
    {
        if (result.Succeeded)
        {
            return;
        }

        _logger.LogWarning("tailscale {Command} exited {Code}: {Message}", command, result.ExitCode, result.Message);
        throw new InvalidOperationException($"tailscale {command} failed: {result.Message}");
    }
}
