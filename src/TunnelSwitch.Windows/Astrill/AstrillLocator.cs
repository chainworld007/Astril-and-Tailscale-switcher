using Microsoft.Win32;

namespace TunnelSwitch.Windows.Astrill;

/// <summary>Reads Astrill's install folder and adapter GUID from its 32-bit registry key.</summary>
public sealed class AstrillLocator
{
    private const string KeyPath = @"SOFTWARE\Astrill";

    public string? InstallDirectory
    {
        get
        {
            using var key = OpenKey(writable: false);
            var path = key?.GetValue("InstallPath") as string;
            return string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        }
    }

    public string? AppPath => Combine("astrill.exe");

    public string? TapctlPath => Combine("tapctl.exe");

    public bool IsInstalled => AppPath is { } path && File.Exists(path);

    public Guid? ReadDriverGuid()
    {
        using var key = OpenKey(writable: false);
        return key?.GetValue("DriverGuid") is string value && Guid.TryParse(value, out var guid) ? guid : null;
    }

    public void WriteDriverGuid(Guid guid)
    {
        using var key = OpenKey(writable: true) ?? throw new InvalidOperationException("Astrill's registry key is missing.");
        key.SetValue("DriverGuid", guid.ToString("B").ToUpperInvariant(), RegistryValueKind.String);
    }

    private string? Combine(string file) => InstallDirectory is { } dir ? Path.Combine(dir, file) : null;

    private static RegistryKey? OpenKey(bool writable)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        return baseKey.OpenSubKey(KeyPath, writable);
    }
}
