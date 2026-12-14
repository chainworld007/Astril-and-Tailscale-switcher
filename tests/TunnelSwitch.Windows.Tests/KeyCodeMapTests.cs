using TunnelSwitch.Core.Input;
using TunnelSwitch.Windows.Input;

namespace TunnelSwitch.Windows.Tests;

public class KeyCodeMapTests
{
    [Fact]
    public void Astrill_hotkey_presses_modifiers_then_key_and_releases_in_reverse()
    {
        var strokes = KeyCodeMap.BuildSequence(HotkeyGesture.Parse("Ctrl+Alt+Shift+A"));

        Assert.Equal(
        [
            new KeyStroke(0x11, false, false),
            new KeyStroke(0x12, false, false),
            new KeyStroke(0x10, false, false),
            new KeyStroke(0x41, false, false),
            new KeyStroke(0x41, true, false),
            new KeyStroke(0x10, true, false),
            new KeyStroke(0x12, true, false),
            new KeyStroke(0x11, true, false),
        ], strokes);
    }

    [Theory]
    [InlineData("A", 0x41, false)]
    [InlineData("Z", 0x5A, false)]
    [InlineData("0", 0x30, false)]
    [InlineData("9", 0x39, false)]
    [InlineData("F1", 0x70, false)]
    [InlineData("F12", 0x7B, false)]
    [InlineData("F24", 0x87, false)]
    [InlineData("Space", 0x20, false)]
    [InlineData("Pause", 0x13, false)]
    [InlineData("Home", 0x24, true)]
    [InlineData("Delete", 0x2E, true)]
    [InlineData("Up", 0x26, true)]
    public void Keys_map_to_virtual_key_codes(string key, int vk, bool extended)
    {
        Assert.Equal(((ushort)vk, extended), KeyCodeMap.Map(key));
    }

    [Fact]
    public void Every_key_the_parser_accepts_has_a_mapping()
    {
        var mapped = HotkeyGesture.KnownKeys.Select(KeyCodeMap.Map).ToArray();

        Assert.Equal(HotkeyGesture.KnownKeys.Count, mapped.Select(m => m.VirtualKey).Distinct().Count());
    }

    [Fact]
    public void Win_modifier_uses_the_left_windows_key()
    {
        var strokes = KeyCodeMap.BuildSequence(HotkeyGesture.Parse("Win+F9"));

        Assert.Equal(new KeyStroke(KeyCodeMap.LeftWindows, false, false), strokes[0]);
        Assert.Equal(new KeyStroke(KeyCodeMap.LeftWindows, true, false), strokes[^1]);
    }

    [Fact]
    public void Unmapped_key_throws()
    {
        Assert.Throws<ArgumentException>(() => KeyCodeMap.Map("Banana"));
    }
}
