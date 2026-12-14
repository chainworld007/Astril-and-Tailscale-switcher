using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.App.Shell;

/// <summary>Swaps the token dictionary between dark, light and a high contrast set built from system colors.</summary>
public sealed class ThemeManager
{
    public static readonly string[] TokenKeys =
    [
        "Window", "Card", "Hover", "BorderSubtle", "BorderStrong", "TextPrimary", "TextSecondary", "TextTertiary",
        "TextDisabled", "FocusRing", "AstrillAccent", "AstrillTint", "AstrillInk", "TailscaleAccent", "TailscaleTint",
        "TailscaleInk", "Direct", "Success", "Warning", "Error",
    ];

    private Application? _app;
    private ResourceDictionary? _tokens;
    private ThemePreference _preference;

    public event EventHandler? Changed;

    public bool IsDark { get; private set; } = true;

    public bool IsHighContrast { get; private set; }

    public static Uri TokensUri(bool dark) =>
        new($"pack://application:,,,/TunnelSwitch;component/Themes/Tokens.{(dark ? "Dark" : "Light")}.xaml", UriKind.Absolute);

    public static bool SystemUsesDarkApps() => ReadPersonalize("AppsUseLightTheme") == 0;

    public static bool SystemUsesLightTaskbar() => ReadPersonalize("SystemUsesLightTheme") == 1;

    public void Initialize(Application app, ThemePreference preference)
    {
        _app = app;
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility)
            {
                app.Dispatcher.BeginInvoke(() => Apply(_preference));
            }
        };
        SystemParameters.StaticPropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
            {
                app.Dispatcher.BeginInvoke(() => Apply(_preference));
            }
        };
        Apply(preference);
    }

    /// <param name="forceHighContrast">Overrides the Windows high contrast setting (gallery previews).</param>
    public void Apply(ThemePreference preference, bool? forceHighContrast = null)
    {
        if (_app is null)
        {
            return;
        }

        _preference = preference;
        IsHighContrast = forceHighContrast ?? SystemParameters.HighContrast;
        IsDark = preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => SystemUsesDarkApps(),
        };

        var dictionary = IsHighContrast ? BuildHighContrast() : new ResourceDictionary { Source = TokensUri(IsDark) };
        var merged = _app.Resources.MergedDictionaries;
        if (_tokens is not null)
        {
            merged.Remove(_tokens);
        }

        foreach (var stale in merged.Where(d => d.Source?.OriginalString.Contains("Tokens.", StringComparison.Ordinal) == true).ToList())
        {
            merged.Remove(stale);
        }

        // Merged dictionaries are searched last-first, so the active tokens go at the end.
        merged.Add(dictionary);
        _tokens = dictionary;
        _app.ThemeMode = IsHighContrast ? ThemeMode.System : IsDark ? ThemeMode.Dark : ThemeMode.Light;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static ResourceDictionary BuildHighContrast()
    {
        var map = new Dictionary<string, Color>
        {
            ["Window"] = SystemColors.WindowColor,
            ["Card"] = SystemColors.WindowColor,
            ["Hover"] = SystemColors.WindowColor,
            ["BorderSubtle"] = SystemColors.WindowTextColor,
            ["BorderStrong"] = SystemColors.HighlightColor,
            ["TextPrimary"] = SystemColors.WindowTextColor,
            ["TextSecondary"] = SystemColors.WindowTextColor,
            ["TextTertiary"] = SystemColors.WindowTextColor,
            ["TextDisabled"] = SystemColors.GrayTextColor,
            ["FocusRing"] = SystemColors.HighlightColor,
            ["AstrillAccent"] = SystemColors.HighlightColor,
            ["AstrillTint"] = SystemColors.WindowColor,
            ["AstrillInk"] = SystemColors.HighlightTextColor,
            ["TailscaleAccent"] = SystemColors.HighlightColor,
            ["TailscaleTint"] = SystemColors.WindowColor,
            ["TailscaleInk"] = SystemColors.HighlightTextColor,
            ["Direct"] = SystemColors.WindowTextColor,
            ["Success"] = SystemColors.WindowTextColor,
            ["Warning"] = SystemColors.WindowTextColor,
            ["Error"] = SystemColors.WindowTextColor,
        };

        var dictionary = new ResourceDictionary();
        foreach (var (key, color) in map)
        {
            dictionary[$"Color.{key}"] = color;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            dictionary[$"Brush.{key}"] = brush;
        }

        return dictionary;
    }

    private static int? ReadPersonalize(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue(name) as int?;
    }
}
