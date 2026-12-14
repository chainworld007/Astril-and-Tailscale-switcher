using TunnelSwitch.Core.Input;

namespace TunnelSwitch.Core.Tests;

public class HotkeyGestureTests
{
    [Fact]
    public void Parses_the_configured_astrill_hotkey()
    {
        var gesture = HotkeyGesture.Parse("Ctrl+Alt+Shift+A");

        Assert.Equal(new HotkeyGesture(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, "A"), gesture);
    }

    [Theory]
    [InlineData("shift + ctrl + f12", "Ctrl+Shift+F12")]
    [InlineData("Win+Alt+pageup", "Alt+Win+PageUp")]
    [InlineData("Control+0", "Ctrl+0")]
    public void Normalizes_case_spacing_and_modifier_order(string input, string expected)
    {
        Assert.Equal(expected, HotkeyGesture.Parse(input).ToString());
    }

    [Theory]
    [InlineData("", "Enter a hotkey such as Ctrl+Alt+Shift+A.")]
    [InlineData("A", "Use at least one of Ctrl, Alt, Shift or Win so the key never types into another app.")]
    [InlineData("Ctrl+Alt", "Add a key after the modifiers, for example Ctrl+Alt+Shift+A.")]
    [InlineData("Ctrl+A+B", "Use exactly one key besides Ctrl, Alt, Shift and Win.")]
    [InlineData("Ctrl+Ctrl+A", "Ctrl appears twice.")]
    [InlineData("Ctrl+Banana", "Banana is not a supported key.")]
    [InlineData("Ctrl++A", "The hotkey has an empty part.")]
    public void Rejects_invalid_gestures_with_a_reason(string input, string error)
    {
        var ok = HotkeyGesture.TryParse(input, out var gesture, out var message);

        Assert.False(ok);
        Assert.Null(gesture);
        Assert.Equal(error, message);
    }

    [Fact]
    public void Known_keys_cover_letters_digits_and_function_keys()
    {
        Assert.Equal(26 + 10 + 24 + 12, HotkeyGesture.KnownKeys.Count);
        Assert.Contains("F24", HotkeyGesture.KnownKeys);
        Assert.Contains("Pause", HotkeyGesture.KnownKeys);
    }
}
