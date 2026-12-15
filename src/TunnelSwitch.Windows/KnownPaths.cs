namespace TunnelSwitch.Windows;

public static class KnownPaths
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TunnelSwitch");

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string StateFile => Path.Combine(DataDirectory, "state.json");

    public static string LogDirectory => Path.Combine(DataDirectory, "logs");

    public static string SuppressedDirectory => Path.Combine(DataDirectory, "suppressed");

    /// <summary>Where Tailscale's Startup shortcut waits while Tunnel Switch owns sign-in startup.</summary>
    public static string SuppressedTailscaleShortcut => Path.Combine(SuppressedDirectory, "Tailscale.lnk");

    public static string TailscaleDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale");

    public static string TailscaleCli => Path.Combine(TailscaleDirectory, "tailscale.exe");

    public static string TailscaleTray => Path.Combine(TailscaleDirectory, "tailscale-ipn.exe");

    public static string TailscaleStartupShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Tailscale.lnk");

    public static IReadOnlyList<string> ProgramFilesRoots { get; } =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
    ];

    public static bool IsUnderProgramFiles(string path)
    {
        var full = Path.GetFullPath(path);
        return ProgramFilesRoots.Any(root =>
            root.Length > 0
            && full.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    public static void RequireInstalledExecutable(string path)
    {
        if (!IsUnderProgramFiles(path))
        {
            throw new System.Security.SecurityException("Install under Program Files to enable elevated startup.");
        }

        // Reject junctions in the parent chain as well as links at the leaf.
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            throw new FileNotFoundException("The installed executable was not found.", path);
        }

        for (FileSystemInfo? item = file; item != null; item = item is FileInfo f ? f.Directory : ((DirectoryInfo)item).Parent)
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new System.Security.SecurityException("The installation path contains a link or junction.");
            }
        }
    }
}
