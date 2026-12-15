using TunnelSwitch.Core.Ports;

namespace TunnelSwitch.Windows.Startup;

/// <summary>Reads the parts of the installation that live outside Tunnel Switch's settings.</summary>
public sealed class WindowsInstallEnvironment(TimeProvider time) : IInstallEnvironment
{
    // JsonFiles.WriteAtomic replaces the real file within milliseconds; anything older was interrupted.
    private static readonly TimeSpan InterruptedAge = TimeSpan.FromMinutes(5);

    public string RunningFrom => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    public string? InstalledExecutable
    {
        get
        {
            if (Environment.ProcessPath is not { } process)
            {
                return null;
            }

            var target = Path.GetFullPath(ScheduledTaskManager.ResolveTaskTarget(process, File.Exists));
            return KnownPaths.IsUnderProgramFiles(target) ? target : null;
        }
    }

    public bool FileExists(string path) => File.Exists(path);

    public bool AstrillAutostartPresent() => StartupOwnership.AstrillAutostartPresent();

    public bool TailscaleStartupShortcutPresent() => File.Exists(KnownPaths.TailscaleStartupShortcut);

    public bool SuppressedTailscaleShortcutPresent() => File.Exists(KnownPaths.SuppressedTailscaleShortcut);

    public IReadOnlyList<string> FindInterruptedWrites()
    {
        var cutoff = time.GetUtcNow().UtcDateTime - InterruptedAge;
        var found = new List<string>();
        foreach (var path in Candidates())
        {
            try
            {
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) < cutoff)
                {
                    found.Add(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return found;
    }

    public void DeleteInterruptedWrite(string path)
    {
        // Only ever delete the two temporary names JsonFiles.WriteAtomic uses.
        if (!Candidates().Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Only Tunnel Switch's own temporary files can be removed.");
        }

        File.Delete(path);
    }

    private static string[] Candidates() => [KnownPaths.SettingsFile + ".tmp", KnownPaths.StateFile + ".tmp"];
}
