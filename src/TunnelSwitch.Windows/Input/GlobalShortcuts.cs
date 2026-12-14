using System.Runtime.InteropServices;
using TunnelSwitch.Core.Model;

namespace TunnelSwitch.Windows.Input;

/// <summary>The WPF window owns the handle. Register and release the whole group on its UI thread.</summary>
public sealed partial class GlobalShortcuts(nint window) : IDisposable
{
    public const int Message = 0x0312; // WM_HOTKEY
    private const uint Modifiers = 0x4000 | 0x0002 | 0x0001; // NOREPEAT | CONTROL | ALT
    private const int BaseId = 0x5450;
    private static readonly VpnMode[] Modes = [VpnMode.Direct, VpnMode.Astrill, VpnMode.Tailscale];
    private int _registered;

    public bool SetEnabled(bool enabled)
    {
        if (!enabled) Dispose();
        while (enabled && _registered < Modes.Length)
        {
            if (RegisterHotKey(window, BaseId + _registered, Modifiers, (uint)('0' + _registered)) == 0)
            {
                Dispose();
                return false;
            }
            _registered++;
        }
        return true;
    }

    public VpnMode? Resolve(nint id)
    {
        var index = id - BaseId;
        return index >= 0 && index < _registered ? Modes[(int)index] : null;
    }

    public void Dispose()
    {
        while (_registered > 0) UnregisterHotKey(window, BaseId + --_registered);
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int UnregisterHotKey(nint hwnd, int id);
}
