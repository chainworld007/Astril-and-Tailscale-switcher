using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunnelSwitch.Core.Input;
using TunnelSwitch.Core.Switching;
using Windows.Win32;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace TunnelSwitch.Windows.Input;

public static class DesktopState
{
    /// <summary>False while the workstation is locked or a UAC or other secure desktop has the input.</summary>
    public static bool IsInputDesktopAvailable()
    {
        using var desktop = PInvoke.OpenInputDesktop_SafeHandle(default, false, DESKTOP_ACCESS_FLAGS.DESKTOP_READOBJECTS);
        if (desktop.IsInvalid)
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[256];
        if (!PInvoke.GetUserObjectInformation(desktop, USER_OBJECT_INFORMATION_INDEX.UOI_NAME, buffer, out var needed))
        {
            return false;
        }

        var length = (int)Math.Min(needed, (uint)buffer.Length);
        var name = MemoryMarshal.Cast<byte, char>(buffer[..length]).ToString().TrimEnd('\0');
        return string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class HotkeySender(ILogger<HotkeySender>? logger = null)
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    public async Task SendAsync(HotkeyGesture gesture, CancellationToken ct)
    {
        if (!DesktopState.IsInputDesktopAvailable())
        {
            throw new StepFailedException(
                "The screen is locked or a secure prompt is open, so Astrill's hotkey can't be sent. Unlock and switch again.");
        }

        for (var attempt = 0; attempt < 30 && AnyModifierHeld(); attempt++)
        {
            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        if (AnyModifierHeld())
        {
            throw new StepFailedException("Let go of Ctrl, Alt, Shift and Win so Astrill's hotkey can be sent.");
        }

        ct.ThrowIfCancellationRequested();
        if (!DesktopState.IsInputDesktopAvailable())
        {
            throw new StepFailedException("Unlock the desktop before switching.");
        }
        Send(KeyCodeMap.BuildSequence(gesture));
        _logger.LogInformation("Sent {Gesture}", gesture);
    }

    private static bool AnyModifierHeld() =>
        KeyCodeMap.PhysicalModifiers.Any(vk => (PInvoke.GetAsyncKeyState(vk) & 0x8000) != 0);

    private static unsafe void Send(IReadOnlyList<KeyStroke> strokes)
    {
        var inputs = new INPUT[strokes.Count];
        for (var i = 0; i < strokes.Count; i++)
        {
            var flags = default(KEYBD_EVENT_FLAGS);
            if (strokes[i].KeyUp) flags |= KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP;
            if (strokes[i].Extended) flags |= KEYBD_EVENT_FLAGS.KEYEVENTF_EXTENDEDKEY;
            inputs[i].type = INPUT_TYPE.INPUT_KEYBOARD;
            inputs[i].Anonymous.ki = new KEYBDINPUT { wVk = (VIRTUAL_KEY)strokes[i].VirtualKey, dwFlags = flags };
        }

        var sent = PInvoke.SendInput(inputs, sizeof(INPUT));
        if (sent != inputs.Length)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows blocked the Astrill hotkey (SendInput).");
        }
    }
}
