using System.Runtime.InteropServices;
using TunnelSwitch.Core.Input;

namespace TunnelSwitch.Windows.Input;

/// <summary>
/// Tells whether an app on this desktop has registered a gesture as its global hotkey. Windows has no query for
/// this, so the check registers the gesture and releases it at once. An app that registers the same gesture in
/// that instant would fail, so callers should poll sparingly.
/// </summary>
public static partial class HotkeyRegistration
{
    private const int ProbeId = 0x5460;
    private const uint NoRepeat = 0x4000;
    private const int AlreadyRegistered = 1409; // ERROR_HOTKEY_ALREADY_REGISTERED

    public static bool IsTaken(HotkeyGesture gesture)
    {
        var modifiers = KeyCodeMap.RegistrationModifiers(gesture.Modifiers) | NoRepeat;
        var key = KeyCodeMap.Map(gesture.Key).VirtualKey;

        // A null window ties the probe to this thread, so the release must stay on the same call.
        if (RegisterHotKey(0, ProbeId, modifiers, key) != 0)
        {
            UnregisterHotKey(0, ProbeId);
            return false;
        }

        return Marshal.GetLastPInvokeError() == AlreadyRegistered;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int UnregisterHotKey(nint hwnd, int id);
}
