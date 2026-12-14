using System.Globalization;
using System.Xml.Linq;

namespace TunnelSwitch.App.Tests;

/// <summary>Re-checks the hand-calculated WCAG ratios from section 7 against the token files.</summary>
public class ContrastTests
{
    private static readonly Lazy<IReadOnlyDictionary<string, Rgb>> Dark = new(() => LoadTokens("Tokens.Dark.xaml"));
    private static readonly Lazy<IReadOnlyDictionary<string, Rgb>> Light = new(() => LoadTokens("Tokens.Light.xaml"));

    public static TheoryData<string, string, string, double> DocumentedRatios => new()
    {
        { "dark", "TextPrimary", "Card", 15.8 },
        { "dark", "TextSecondary", "Card", 8.1 },
        { "dark", "TextTertiary", "Card", 4.7 },
        { "dark", "AstrillAccent", "Card", 7.4 },
        { "dark", "TailscaleAccent", "Card", 6.1 },
        { "dark", "AstrillInk", "AstrillAccent", 8.0 },
        { "dark", "TailscaleInk", "TailscaleAccent", 6.7 },
        { "light", "AstrillInk", "AstrillAccent", 4.7 },
        { "light", "TailscaleInk", "TailscaleAccent", 4.6 },
    };

    public static TheoryData<string> Themes => new() { "dark", "light" };

    [Theory]
    [MemberData(nameof(DocumentedRatios))]
    public void Documented_ratio_matches_the_tokens(string theme, string foreground, string background, double documented)
    {
        var ratio = Ratio(Tokens(theme)[foreground], Tokens(theme)[background]);

        Assert.InRange(ratio, documented - 0.15, documented + 0.15);
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Body_text_meets_AA_on_window_and_card(string theme)
    {
        var t = Tokens(theme);
        foreach (var text in new[] { "TextPrimary", "TextSecondary", "TextTertiary", "Success", "Warning", "Error" })
        {
            foreach (var surface in new[] { "Window", "Card" })
            {
                Assert.True(Ratio(t[text], t[surface]) >= 4.5, $"{theme}: {text} on {surface} is {Ratio(t[text], t[surface]):0.00}:1");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Focus_ring_exceeds_12_to_1_on_every_surface_it_can_sit_on(string theme)
    {
        var t = Tokens(theme);
        foreach (var surface in new[] { "Window", "Card", "AstrillTint", "TailscaleTint" })
        {
            Assert.True(Ratio(t["FocusRing"], t[surface]) > 12, $"{theme}: focus ring on {surface} is {Ratio(t["FocusRing"], t[surface]):0.00}:1");
        }
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Active_tile_hint_uses_secondary_text_because_tertiary_is_too_faint_on_tints(string theme)
    {
        var t = Tokens(theme);
        foreach (var tint in new[] { "AstrillTint", "TailscaleTint" })
        {
            var secondary = Ratio(t["TextSecondary"], t[tint]);
            Assert.True(Math.Round(secondary, 1) >= 6.4, $"{theme}: secondary on {tint} is {secondary:0.00}:1");
            Assert.True(Ratio(t["TextPrimary"], t[tint]) >= 4.5);
        }
    }

    [Fact]
    public void Tertiary_text_is_below_4_to_1_on_the_dark_astrill_tint()
    {
        Assert.True(Ratio(Dark.Value["TextTertiary"], Dark.Value["AstrillTint"]) < 4.0);
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Pill_text_meets_AA_on_both_accent_fills(string theme)
    {
        var t = Tokens(theme);

        Assert.True(Ratio(t["AstrillInk"], t["AstrillAccent"]) >= 4.5);
        Assert.True(Ratio(t["TailscaleInk"], t["TailscaleAccent"]) >= 4.5);
    }

    [Theory]
    [MemberData(nameof(Themes))]
    public void Accents_are_visible_as_ui_components_on_cards_and_tints(string theme)
    {
        var t = Tokens(theme);

        Assert.True(Ratio(t["AstrillAccent"], t["AstrillTint"]) >= 3.0);
        Assert.True(Ratio(t["TailscaleAccent"], t["TailscaleTint"]) >= 3.0);
        Assert.True(Ratio(t["Direct"], t["Card"]) >= 3.0);
    }

    [Fact]
    public void Both_token_files_define_the_same_twenty_colors()
    {
        Assert.Equal(20, Dark.Value.Count);
        Assert.Equal(Dark.Value.Keys.Order(), Light.Value.Keys.Order());
        Assert.Equal(Shell.ThemeManager.TokenKeys.Order(), Dark.Value.Keys.Order());
    }

    public static double Ratio(Rgb a, Rgb b)
    {
        var (l1, l2) = (Luminance(a), Luminance(b));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static double Luminance(Rgb c) =>
        0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);

    private static double Channel(byte value)
    {
        var s = value / 255.0;
        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    private static IReadOnlyDictionary<string, Rgb> Tokens(string theme) => theme == "dark" ? Dark.Value : Light.Value;

    private static IReadOnlyDictionary<string, Rgb> LoadTokens(string file)
    {
        var path = Path.Combine(RepoRoot(), "src", "TunnelSwitch.App", "Themes", file);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        return XDocument.Load(path).Root!
            .Elements(wpf + "Color")
            .ToDictionary(
                e => ((string)e.Attribute(x + "Key")!).Replace("Color.", "", StringComparison.Ordinal),
                e => Rgb.Parse(e.Value.Trim()));
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TunnelSwitch.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Run the tests from inside the repository.");
    }

    public readonly record struct Rgb(byte R, byte G, byte B)
    {
        public static Rgb Parse(string hex) => new(
            byte.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            byte.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
    }
}
