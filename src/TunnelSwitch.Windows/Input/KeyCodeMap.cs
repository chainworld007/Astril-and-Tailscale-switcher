using TunnelSwitch.Core.Input;

namespace TunnelSwitch.Windows.Input;

public readonly record struct KeyStroke(ushort VirtualKey, bool KeyUp, bool Extended);

public static class KeyCodeMap
{
    public const ushort Shift = 0x10;
    public const ushort Control = 0x11;
    public const ushort Alt = 0x12;
    public const ushort LeftWindows = 0x5B;
    public const ushort RightWindows = 0x5C;

    private static readonly Dictionary<string, (ushort Vk, bool Extended)> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Space"] = (0x20, false),
        ["PageUp"] = (0x21, true),
        ["PageDown"] = (0x22, true),
        ["End"] = (0x23, true),
        ["Home"] = (0x24, true),
        ["Left"] = (0x25, true),
        ["Up"] = (0x26, true),
        ["Right"] = (0x27, true),
        ["Down"] = (0x28, true),
        ["Insert"] = (0x2D, true),
        ["Delete"] = (0x2E, true),
        ["Pause"] = (0x13, false),
    };

    public static IReadOnlyList<ushort> PhysicalModifiers { get; } = [Shift, Control, Alt, LeftWindows, RightWindows];

    public static (ushort VirtualKey, bool Extended) Map(string key)
    {
        if (key.Length == 1 && char.IsAsciiLetterUpper(char.ToUpperInvariant(key[0])))
        {
            return (char.ToUpperInvariant(key[0]), false);
        }

        if (key.Length == 1 && char.IsAsciiDigit(key[0]))
        {
            return (key[0], false);
        }

        if (key.Length is 2 or 3 && (key[0] is 'F' or 'f') && int.TryParse(key.AsSpan(1), out var function) && function is >= 1 and <= 24)
        {
            return ((ushort)(0x70 + function - 1), false);
        }

        return Named.TryGetValue(key, out var named)
            ? named
            : throw new ArgumentException($"{key} has no virtual-key mapping.", nameof(key));
    }

    /// <summary>The MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN flags that RegisterHotKey expects.</summary>
    public static uint RegistrationModifiers(HotkeyModifiers modifiers)
    {
        var flags = 0u;
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) flags |= 0x0001;
        if (modifiers.HasFlag(HotkeyModifiers.Control)) flags |= 0x0002;
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) flags |= 0x0004;
        if (modifiers.HasFlag(HotkeyModifiers.Windows)) flags |= 0x0008;
        return flags;
    }

    /// <summary>Modifiers down, key down, key up, modifiers up in reverse order.</summary>
    public static IReadOnlyList<KeyStroke> BuildSequence(HotkeyGesture gesture)
    {
        var modifiers = new List<ushort>(4);
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Control)) modifiers.Add(Control);
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Alt)) modifiers.Add(Alt);
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Shift)) modifiers.Add(Shift);
        if (gesture.Modifiers.HasFlag(HotkeyModifiers.Windows)) modifiers.Add(LeftWindows);

        var (vk, extended) = Map(gesture.Key);
        var strokes = new List<KeyStroke>(modifiers.Count * 2 + 2);
        strokes.AddRange(modifiers.Select(m => new KeyStroke(m, false, false)));
        strokes.Add(new KeyStroke(vk, false, extended));
        strokes.Add(new KeyStroke(vk, true, extended));
        strokes.AddRange(Enumerable.Reverse(modifiers).Select(m => new KeyStroke(m, true, false)));
        return strokes;
    }
}
