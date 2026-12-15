using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TunnelSwitch.App.Hosting;
using TunnelSwitch.Core.Installation;
using TunnelSwitch.Core.Ipc;
using TunnelSwitch.Windows.Ipc;
using TunnelSwitch.Core.Classification;
using TunnelSwitch.Core.Model;
using TunnelSwitch.Core.Ports;
using TunnelSwitch.Core.Probing;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;
using TunnelSwitch.Core.Switching;
using TunnelSwitch.Windows;
using TunnelSwitch.Windows.Network;
using TunnelSwitch.Windows.Shell;
using TunnelSwitch.Windows.Startup;
using TunnelSwitch.Windows.Tailscale;
using Out = System.Console;

namespace TunnelSwitch.App.Headless;

/// <summary>
/// Headless entry points: a read-only probe, a switch without the window (Phase 2 round trips), and
/// uninstall cleanup. TunnelSwitch.exe is a GUI app, so pipe its output (for example "| Out-Host")
/// to make the shell wait for it.
/// </summary>
public static class ConsoleRunner
{
    public static int Run(CommandLineOptions options)
    {
        AttachOutput();
        try
        {
            return RunAsync(options).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Out.Error.WriteLine($"Tunnel Switch: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(CommandLineOptions options)
    {
        if (options.Error is not null)
        {
            Out.Error.WriteLine(options.Error);
            Out.Error.WriteLine(CommandLineOptions.Usage);
            return 2;
        }

        if (options.Help)
        {
            Out.WriteLine(CommandLineOptions.Usage);
            return 0;
        }

        if (options.Status || (options.Mode.HasValue && !options.Console))
        {
            var request = options.Status ? new PipeRequest(PipeCommand.GetStatus) : new PipeRequest(PipeCommand.SwitchMode, options.Mode);
            var response = await PipeClient.SendAsync(request, TimeSpan.FromSeconds(2));
            if (response is null)
            {
                Out.Error.WriteLine("Tunnel Switch is not responding. Open the tray app first.");
                return 4;
            }
            (response.Ok ? Out.Out : Out.Error).WriteLine(response.Message);
            return response.Ok ? 0 : 1;
        }

        if (options.Probe)
        {
            return await ProbeAsync(options);
        }

        if (options.CheckInstall)
        {
            // Only an elevated process can read a sign-in task whose DACL leaves the user out.
            if (!Elevation.IsElevated)
            {
                Out.Error.WriteLine("Run this command from an elevated terminal.");
                return 3;
            }

            if (!options.Fix)
            {
                return CheckInstall();
            }

            using var instance = new Mutex(false, Program.InstanceName, out var created);
            if (!created)
            {
                Out.Error.WriteLine("Tunnel Switch is running. Quit the tray app first, or use Settings → Installation → Fix problems.");
                return 4;
            }

            DataFolder.EnsureSecured(KnownPaths.DataDirectory);
            return await RepairInstallAsync();
        }

        if (options.UninstallCleanup || options.Mode.HasValue)
        {
            if (!Elevation.IsElevated)
            {
                Out.Error.WriteLine("Run this command from an elevated terminal.");
                return 3;
            }

            // Keep the handle open across awaits, including rollback and shutdown.
            using var instance = new Mutex(false, Program.InstanceName, out var created);
            if (!created)
            {
                Out.Error.WriteLine("Tunnel Switch is already running. Quit the tray app first.");
                return 4;
            }

            DataFolder.EnsureSecured(KnownPaths.DataDirectory);
            return options.Mode is { } mode ? await SwitchAsync(mode) : await CleanupAsync();
        }

        Out.Error.WriteLine("With --console, add --probe or --mode <astrill|tailscale|direct>.");
        return 2;
    }

    private static async Task<int> ProbeAsync(CommandLineOptions options)
    {
        using var host = AppHost.CreateBuilder(new AppHostOptions(LogToFile: false, null, ReadOnlyFiles: true)).Build();
        var services = host.Services;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var snapshot = await services.GetRequiredService<ISystemProbe>().CaptureAsync(timeout.Token);
        if (options.IncludePublicIp)
        {
            snapshot = snapshot with { PublicIp = await services.GetRequiredService<IPublicIpProbe>().ProbeAsync(timeout.Token) };
        }

        var classification = ModeClassifier.Classify(snapshot);
        var desired = services.GetRequiredService<IStateFile>().Current.DesiredMode;
        var defaultRoutes = services.GetRequiredService<RouteProbe>().DefaultRoutes();

        if (options.Json)
        {
            var document = new { snapshot, classification, desired, defaultRoutes, elevated = Elevation.IsElevated };
            Out.WriteLine(JsonSerializer.Serialize(document, JsonFiles.Options));
        }
        else
        {
            Out.Write(FormatProbe(snapshot, classification, desired, defaultRoutes));
        }

        return snapshot.IsComplete ? 0 : 1;
    }

    private static async Task<int> SwitchAsync(VpnMode mode)
    {
        using var host = AppHost.CreateBuilder(new AppHostOptions(LogToFile: true, null, ReadOnlyFiles: false)).Build();
        AppHost.LogSession(host.Services.GetRequiredService<ILogger<SwitchCoordinator>>(), console: true);
        var coordinator = host.Services.GetRequiredService<SwitchCoordinator>();
        var store = host.Services.GetRequiredService<StateStore>();
        var printer = new StagePrinter();
        store.Changed += (_, s) => printer.Print(s.State);
        Out.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Out.WriteLine("Cancelling after the current step…");
            coordinator.Cancel();
        };

        Out.WriteLine($"Switching to {ModeText.Name(mode)}…");
        var result = await coordinator.SwitchAsync(mode, SwitchOrigin.Console);
        Out.WriteLine();
        Out.WriteLine($"Result: {result.Outcome} → {result.FinalName}{(result.Verified ? " (verified)" : "")}");
        if (result.Reason is not null)
        {
            Out.WriteLine($"Reason: {result.Reason}");
        }

        return result.Succeeded ? 0 : 1;
    }

    private static int CheckInstall()
    {
        // Read-only: settings and state are loaded but never written, and a corrupt file isn't moved aside.
        using var host = AppHost.CreateBuilder(new AppHostOptions(LogToFile: false, null, ReadOnlyFiles: true)).Build();
        var report = host.Services.GetRequiredService<InstallationDoctor>().Inspect();
        Out.Write(FormatInstallReport(report));
        if (report.NeedsRepair)
        {
            Out.WriteLine("Run again with --fix to repair. Quit the tray app first.");
        }

        return report.NeedsRepair ? 1 : 0;
    }

    private static async Task<int> RepairInstallAsync()
    {
        using var host = AppHost.CreateBuilder(new AppHostOptions(LogToFile: true, null, ReadOnlyFiles: false)).Build();
        AppHost.LogSession(host.Services.GetRequiredService<ILogger<InstallationDoctor>>(), console: true);
        var repair = await host.Services.GetRequiredService<InstallationDoctor>().RepairAsync(CancellationToken.None);
        Out.Write(FormatInstallReport(repair.Before));
        Out.WriteLine();
        Out.WriteLine(repair.Summary);
        if (repair.After.Issues.Count > 0)
        {
            Out.WriteLine();
            Out.WriteLine("Still present:");
            Out.Write(FormatIssues(repair.After));
        }

        return repair.After.NeedsRepair ? 1 : 0;
    }

    public static string FormatInstallReport(InstallReport report)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Tunnel Switch installation check  {report.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        text.AppendLine(report.Summary);
        text.Append(FormatIssues(report));
        return text.ToString();
    }

    private static string FormatIssues(InstallReport report)
    {
        var text = new StringBuilder();
        foreach (var issue in report.Issues)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {(issue.CanFix ? "✗" : "–")} {issue.Title}");
            text.AppendLine(CultureInfo.InvariantCulture, $"    {issue.Detail}");
        }

        return text.ToString();
    }

    private static async Task<int> CleanupAsync()
    {
        var stateFile = new StateFile(File.Exists(KnownPaths.StateFile) ? KnownPaths.StateFile : null);
        var ownership = new StartupOwnership(new TailscaleService(stateFile), stateFile);
        new ScheduledTaskManager().Uninstall();
        await ownership.RestoreAsync(CancellationToken.None);
        Out.WriteLine("Removed the logon task and restored Astrill's and Tailscale's own startup.");
        return 0;
    }

    public static string FormatProbe(SystemSnapshot s, ModeClassification classification, VpnMode desired, IReadOnlyList<RouteEntry> defaultRoutes)
    {
        var text = new StringBuilder();
        void Line(string label, string value) => text.AppendLine(CultureInfo.InvariantCulture, $"{label,-16}{value}");

        text.AppendLine(CultureInfo.InvariantCulture, $"Tunnel Switch probe  {s.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}  (read-only{(Elevation.IsElevated ? ", elevated" : "")})");
        Line("Effective mode", $"{classification.Mode}: {classification.Reason}");
        Line("Chosen mode", ModeText.Name(desired));

        var a = s.Astrill;
        Line("Astrill", !a.Installed
            ? "not installed"
            : $"app {(a.AppRunning ? "running" : "not running")}, tunnel {a.Phase}" +
              (a.Protocol != AstrillProtocol.Unknown ? $" ({ModeText.Name(a.Protocol)})" : "") +
              (a.ConnectedSince is { } since ? $" since {since.ToLocalTime():HH:mm:ss}" : ""));
        Line("Astrill adapter", a.Installed ? $"{a.Adapter}, {a.AdapterCount} found, GUID {a.AdapterGuid?.ToString("B") ?? "none"}" : "-");

        var t = s.Tailscale;
        Line("Tailscale", !t.Installed
            ? "not installed"
            : $"service {t.Service} ({t.StartType}), Startup shortcut {(t.StartupShortcutPresent ? "present" : "absent")}, tray app {(t.TrayAppRunning ? "running" : "not running")}");
        if (t.Status is { } status)
        {
            Line("Tailscale state", $"{status.Backend}, exit node {(status.ExitNode is { } e ? $"{status.ActiveExitNodePeer?.DisplayName ?? e.Id} ({(e.Online ? "online" : "offline")})" : "none")}, " +
                 $"{status.ExitNodeOptions.Count()} exit node option(s)");
        }

        var r = s.Route;
        Line("Egress", $"{r.Egress}{(r.InterfaceName is null ? "" : $" via \"{r.InterfaceName}\"")}; physical default route: {(r.HasPhysicalDefaultRoute ? "yes" : "no")}");
        foreach (var target in r.Targets)
        {
            Line("", $"{target.Address,-10} -> {target.Kind} ({target.InterfaceName ?? "no route"})");
        }

        foreach (var route in defaultRoutes)
        {
            Line("Default route", $"{route.Destination}/{route.PrefixLength} on interface {route.InterfaceIndex}, metric {route.Metric}");
        }

        Line("Public IP", s.PublicIp is { } ip ? $"{ip.Address} {ip.Country ?? ip.CountryCode} (via {ip.Source})" : "not checked (add --ip)");
        Line("Probe errors", s.ProbeErrors.Count == 0 ? "none" : string.Join(", ", s.ProbeErrors));
        return text.ToString();
    }

    private static void AttachOutput()
    {
        if (Out.IsOutputRedirected && Out.IsErrorRedirected)
        {
            return;
        }

        if (ConsoleAttach.ToParent())
        {
            if (!Out.IsOutputRedirected)
            {
                Out.SetOut(new StreamWriter(Out.OpenStandardOutput()) { AutoFlush = true });
            }

            if (!Out.IsErrorRedirected)
            {
                Out.SetError(new StreamWriter(Out.OpenStandardError()) { AutoFlush = true });
            }
        }
    }

    private sealed class StagePrinter
    {
        private readonly Dictionary<string, string> _printed = [];

        public void Print(AppState state)
        {
            if (state is not SwitchingState switching)
            {
                return;
            }

            foreach (var stage in switching.Stages)
            {
                var key = (switching.IsRollback ? "↩ " : "") + stage.Title;
                var line = stage.Status switch
                {
                    StageStatus.Running => $"  … {key}{(stage.Detail is null ? "" : $": {stage.Detail}")}",
                    StageStatus.Done => $"  ✓ {key} ({stage.Duration?.TotalSeconds:0.0} s)",
                    StageStatus.Failed => $"  ✗ {key}: {stage.Detail}",
                    StageStatus.Cancelled => $"  – {key} cancelled",
                    _ => null,
                };

                if (line is not null && (!_printed.TryGetValue(key, out var last) || last != line))
                {
                    _printed[key] = line;
                    Out.WriteLine(line);
                }
            }
        }
    }
}
