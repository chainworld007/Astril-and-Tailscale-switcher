using System.Diagnostics.CodeAnalysis;

namespace TunnelSwitch.Core.Input;

[Flags]
public enum HotkeyModifiers
{
    None = 0,
    Control = 1,
    Alt = 2,
    Shift = 4,
    Windows = 8,
}

public sealed record HotkeyGesture(HotkeyModifiers Modifiers, string Key)
{
    private static readonly string[] NamedKeys =
    [
        "Space", "Insert", "Delete", "Home", "End", "PageUp", "PageDown",
        "Up", "Down", "Left", "Right", "Pause",
    ];

    public static IReadOnlyList<string> KnownKeys { get; } = BuildKnownKeys();

    public static HotkeyGesture Parse(string text) =>
        TryParse(text, out var gesture, out var error) ? gesture : throw new FormatException(error);

    public static bool TryParse(string? text, [NotNullWhen(true)] out HotkeyGesture? gesture, out string? error)
    {
        gesture = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Enter a hotkey such as Ctrl+Alt+Shift+A.";
            return false;
        }

        var modifiers = HotkeyModifiers.None;
        string? key = null;
        foreach (var raw in text.Split('+'))
        {
            var part = raw.Trim();
            var modifier = part.ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => HotkeyModifiers.Control,
                "ALT" => HotkeyModifiers.Alt,
                "SHIFT" => HotkeyModifiers.Shift,
                "WIN" or "WINDOWS" => HotkeyModifiers.Windows,
                _ => HotkeyModifiers.None,
            };

            if (modifier != HotkeyModifiers.None)
            {
                if (modifiers.HasFlag(modifier))
                {
                    error = $"{part} appears twice.";
                    return false;
                }

                modifiers |= modifier;
                continue;
            }

            var known = KnownKeys.FirstOrDefault(k => string.Equals(k, part, StringComparison.OrdinalIgnoreCase));
            if (known is null)
            {
                error = part.Length == 0 ? "The hotkey has an empty part." : $"{part} is not a supported key.";
                return false;
            }

            if (key is not null)
            {
                error = "Use exactly one key besides Ctrl, Alt, Shift and Win.";
                return false;
            }

            key = known;
        }

        if (key is null)
        {
            error = "Add a key after the modifiers, for example Ctrl+Alt+Shift+A.";
            return false;
        }

        if (modifiers == HotkeyModifiers.None)
        {
            error = "Use at least one of Ctrl, Alt, Shift or Win so the key never types into another app.";
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key);
        error = null;
        return true;
    }

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Windows)) parts.Add("Win");
        parts.Add(Key);
        return string.Join('+', parts);
    }

    private static string[] BuildKnownKeys()
    {
        var keys = new List<string>();
        for (var c = 'A'; c <= 'Z'; c++) keys.Add(c.ToString());
        for (var c = '0'; c <= '9'; c++) keys.Add(c.ToString());
        for (var f = 1; f <= 24; f++) keys.Add($"F{f}");
        keys.AddRange(NamedKeys);
        return keys.ToArray();
    }
}
