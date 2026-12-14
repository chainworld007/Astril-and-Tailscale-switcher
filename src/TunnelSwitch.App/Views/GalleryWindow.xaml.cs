using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TunnelSwitch.App.Presentation;
using TunnelSwitch.App.Shell;
using TunnelSwitch.App.ViewModels;
using TunnelSwitch.Core.Settings;
using TunnelSwitch.Core.State;

namespace TunnelSwitch.App.Views;

/// <summary>Every UI state from design data, so the window can be inspected unelevated without touching either VPN.</summary>
public partial class GalleryWindow : Window
{
    private readonly ThemeManager _theme;

    public GalleryWindow(ThemeManager theme, string? initialState = null)
    {
        InitializeComponent();
        _theme = theme;
        foreach (var state in GalleryStates.All)
        {
            StatePicker.Items.Add(state.Name);
        }

        StatePicker.SelectedItem = initialState is not null && GalleryStates.All.Any(s => s.Name == initialState)
            ? initialState
            : GalleryStates.All[0].Name;
    }

    public static MainViewModel CreateViewModel(GalleryState state, AppPage page = AppPage.Home)
    {
        var store = new StateStore();
        store.Update(_ => state.Snapshot);
        var settings = new SettingsStore(null);
        settings.Save(state.Settings);
        var stateFile = new StateFile(null);
        var actions = new NoOpActions();
        var settingsPage = new SettingsViewModel(settings, stateFile, store, actions);
        var viewModel = new MainViewModel(store, settings, actions, new FixedTime(GalleryStates.Now), settingsPage, live: false);
        actions.Navigated += (_, p) => viewModel.ShowPage(p);
        viewModel.ShowPage(page);
        return viewModel;
    }

    /// <summary>Renders each state at 96 and 144 DPI in dark and light to PNG files.</summary>
    public static IReadOnlyList<string> Export(ThemeManager theme, string directory)
    {
        Directory.CreateDirectory(directory);
        var written = new List<string>();
        foreach (var preference in new[] { ThemePreference.Dark, ThemePreference.Light })
        {
            theme.Apply(preference);
            foreach (var state in GalleryStates.All)
            {
                foreach (var scale in new[] { 1.0, 1.5 })
                {
                    var path = Path.Combine(directory, $"{state.Name}.{preference.ToString().ToLowerInvariant()}.{(int)(scale * 96)}dpi.png");
                    File.WriteAllBytes(path, Render(CreateViewModel(state), scale));
                    written.Add(path);
                }
            }

            foreach (var page in new[] { AppPage.Settings, AppPage.FirstRun })
            {
                foreach (var scale in new[] { 1.0, 1.5 })
                {
                    var path = Path.Combine(directory, $"page-{page.ToString().ToLowerInvariant()}.{preference.ToString().ToLowerInvariant()}.{(int)(scale * 96)}dpi.png");
                    File.WriteAllBytes(path, Render(CreateViewModel(GalleryStates.All[0], page), scale));
                    written.Add(path);
                }
            }
        }

        return written;
    }

    public static byte[] Render(MainViewModel viewModel, double scale)
    {
        var shell = new ShellView { DataContext = viewModel };
        var frame = new Border
        {
            Child = shell,
            Background = (Brush)Application.Current.FindResource("Brush.Window"),
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        TextOptions.SetTextFormattingMode(frame, scale <= 1.0 ? TextFormattingMode.Display : TextFormattingMode.Ideal);

        // The first pass lets bindings settle (the Details panel starts visible until IsDetailsOpen binds).
        var height = 560.0;
        for (var pass = 0; pass < 2; pass++)
        {
            frame.Measure(new Size(420, double.PositiveInfinity));
            height = Math.Max(560, frame.DesiredSize.Height);
            frame.Arrange(new Rect(0, 0, 420, height));
            frame.UpdateLayout();
        }

        var bitmap = new RenderTargetBitmap((int)Math.Round(420 * scale), (int)Math.Round(height * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(frame);
        return IconRenderer.EncodePng(bitmap);
    }

    private void OnStateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StatePicker.SelectedItem is string name && GalleryStates.All.FirstOrDefault(s => s.Name == name) is { } state)
        {
            Preview.DataContext = CreateViewModel(state);
        }
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_theme is null || ThemePicker is null)
        {
            return;
        }

        switch (ThemePicker.SelectedIndex)
        {
            case 1:
                _theme.Apply(ThemePreference.Light);
                break;
            case 2:
                _theme.Apply(ThemePreference.Dark, forceHighContrast: true);
                break;
            default:
                _theme.Apply(ThemePreference.Dark);
                break;
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
