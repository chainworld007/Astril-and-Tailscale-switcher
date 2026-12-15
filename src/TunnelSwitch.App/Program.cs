using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using TunnelSwitch.App.Headless;
using TunnelSwitch.Core.Ipc;
using TunnelSwitch.Windows;
using TunnelSwitch.Windows.Ipc;
using TunnelSwitch.Windows.Startup;
using Velopack;

namespace TunnelSwitch.App;

public static class Program
{
    private const int ErrorCancelled = 1223;
    internal const string InstanceName = @"Global\TunnelSwitch-Instance";

    [STAThread]
    public static int Main(string[] args)
    {
        VelopackApp.Build().SetAutoApplyOnStartup(false)
            .OnBeforeUninstallFastCallback(_ => ConsoleRunner.Run(new CommandLineOptions { UninstallCleanup = true }))
            .Run();
        var options = CommandLineOptions.Parse(args);
        if (options.Help || options.Error is not null || options.Console || options.UninstallCleanup
            || options.CheckInstall || options.Status || options.Probe || options.Mode.HasValue)
        {
            return ConsoleRunner.Run(options);
        }

        if (options.Gallery)
        {
            return new App(options).Run();
        }

        if (!Elevation.IsElevated)
        {
            if (options.Background) return 3;
            return HandOff(options);
        }

        using var mutex = new Mutex(false, InstanceName, out var created);
        if (!created)
        {
            return options.Background || Forward(TimeSpan.FromSeconds(2)) ? 0 : 4;
        }

        try
        {
            DataFolder.EnsureSecured(KnownPaths.DataDirectory);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            MessageBox.Show(ex.Message, "Tunnel Switch setup", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
        return new App(options with { FirstRun = options.FirstRun || !File.Exists(KnownPaths.SettingsFile) }).Run();
    }

    /// <summary>
    /// An unelevated launch never runs the app itself: it talks to the elevated instance, starts it
    /// through the logon task (no UAC prompt), or on first run asks for elevation once to create that task.
    /// </summary>
    private static int HandOff(CommandLineOptions options)
    {
        if (Forward(TimeSpan.FromMilliseconds(1500)))
        {
            return 0;
        }

        if (new ScheduledTaskManager().TryRun())
        {
            for (var attempt = 0; attempt < 30; attempt++)
            {
                if (Forward(TimeSpan.FromMilliseconds(500)))
                {
                    return 0;
                }
            }

            MessageBox.Show("The sign-in task didn't respond. Check Task Scheduler or launch as administrator.", "Tunnel Switch");
            return 4;
        }

        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, options.FirstRun ? "--first-run" : "")
                { UseShellExecute = true, Verb = "runas" });
            return 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            MessageBox.Show(
                "Tunnel Switch needs administrator rights to control VPN services and repair the Astrill adapter.",
                "Tunnel Switch", MessageBoxButton.OK, MessageBoxImage.Information);
            return 1;
        }
    }

    private static bool Forward(TimeSpan timeout) =>
        PipeClient.SendAsync(new PipeRequest(PipeCommand.ShowWindow), timeout).GetAwaiter().GetResult() is { Ok: true };
}
