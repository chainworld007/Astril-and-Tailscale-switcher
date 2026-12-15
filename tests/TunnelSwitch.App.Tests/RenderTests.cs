using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TunnelSwitch.App.Presentation;
using TunnelSwitch.App.Shell;
using TunnelSwitch.App.ViewModels;
using TunnelSwitch.App.Views;
using TunnelSwitch.Core.Settings;

namespace TunnelSwitch.App.Tests;

/// <summary>
/// One WPF application on one STA thread for the whole test run; WPF resources belong to the thread that
/// created them, so every test marshals its work here.
/// </summary>
internal static class UiThread
{
    private static readonly Lazy<(Dispatcher Dispatcher, ThemeManager Theme)> Instance = new(Start);

    public static T Run<T>(Func<ThemeManager, T> work) => Instance.Value.Dispatcher.Invoke(() => work(Instance.Value.Theme));

    public static void Run(Action<ThemeManager> work) => Instance.Value.Dispatcher.Invoke(() => work(Instance.Value.Theme));

    private static (Dispatcher, ThemeManager) Start()
    {
        var ready = new TaskCompletionSource<(Dispatcher, ThemeManager)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App(new CommandLineOptions { Gallery = true });
                var theme = new ThemeManager();
                theme.Initialize(app, ThemePreference.Dark);
                ready.SetResult((Dispatcher.CurrentDispatcher, theme));
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                ready.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "WPF test UI thread",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }
}

/// <summary>
/// Loads the real resource dictionaries and renders every gallery state, so a XAML or resource error fails
/// a test instead of the app. The PNGs from --gallery --export are the visual baselines.
/// </summary>
public class RenderTests
{
    [Fact]
    public void Expanded_details_fits_three_enabled_log_and_network_commands()
    {
        UiThread.Run(_ =>
        {
            var vm = GalleryWindow.CreateViewModel(GalleryStates.All[0]);
            vm.ToggleDetailsCommand.Execute(null);
            var view = new TunnelSwitch.App.Views.HomeView { DataContext = vm };
            view.Measure(new Size(420, double.PositiveInfinity));
            view.Arrange(new Rect(0, 0, 420, view.DesiredSize.Height));
            view.UpdateLayout();
            var commands = Buttons(view).Where(b => b.Content is "Check public IP" or "Open logs" or "Export diagnostics").ToList();
            Assert.Equal(3, commands.Count);
            var right = 0.0;
            foreach (var button in commands)
            {
                Assert.NotNull(button.Command);
                Assert.True(button.IsEnabled);
                Assert.True(button.ActualWidth > 0);
                var left = button.TranslatePoint(new Point(), view).X;
                Assert.True(left >= right);
                right = left + button.ActualWidth;
                Assert.True(right <= 420);
                var width = button.ActualWidth;
                button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(width >= button.DesiredSize.Width - 1, $"{button.Content} clipped");
            }
        });

        static IEnumerable<System.Windows.Controls.Button> Buttons(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is System.Windows.Controls.Button button) yield return button;
                else foreach (var nested in Buttons(child)) yield return nested;
            }
        }
    }

    [Fact]
    public void Gallery_matches_the_approved_layouts()
    {
        UiThread.Run(theme =>
        {
            try
            {
                foreach (var preference in new[] { ThemePreference.Dark, ThemePreference.Light })
                {
                    theme.Apply(preference);
                    foreach (var scale in new[] { 1.0, 1.5 })
                    {
                        var suffix = $"{preference.ToString().ToLowerInvariant()}.{(int)(96 * scale)}dpi.png";
                        foreach (var state in GalleryStates.All)
                        {
                            CheckImage($"{state.Name}.{suffix}", GalleryWindow.Render(GalleryWindow.CreateViewModel(state), scale));
                        }
                        foreach (var page in new[] { AppPage.Settings, AppPage.FirstRun })
                        {
                            var vm = GalleryWindow.CreateViewModel(GalleryStates.All[0], page);
                            CheckImage($"page-{page.ToString().ToLowerInvariant()}.{suffix}", GalleryWindow.Render(vm, scale));
                        }
                    }
                }
            }
            finally
            {
                theme.Apply(ThemePreference.Dark);
            }
        });
    }

    private static void CheckImage(string name, byte[] png)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Baselines", name);
        using var reference = File.OpenRead(path);
        using var rendered = new MemoryStream(png);
        var expected = BitmapFrame.Create(reference);
        var actual = BitmapFrame.Create(rendered);
        Assert.Equal((expected.PixelWidth, expected.PixelHeight), (actual.PixelWidth, actual.PixelHeight));
        var stride = actual.PixelWidth * 4;
        var a = new byte[stride * actual.PixelHeight];
        var b = new byte[a.Length];
        new FormatConvertedBitmap(expected, PixelFormats.Bgra32, null, 0).CopyPixels(a, stride, 0);
        new FormatConvertedBitmap(actual, PixelFormats.Bgra32, null, 0).CopyPixels(b, stride, 0);
        // Allow small font rasterization differences without masking a shifted card.
        long delta = 0;
        for (var i = 0; i < a.Length; i++) delta += Math.Abs(a[i] - b[i]);
        var difference = delta / (255.0 * a.Length);
        if (difference > 0.003)
        {
            File.WriteAllBytes(Path.ChangeExtension(path, ".received.png"), png);
            Assert.Fail($"{name} changed by {difference:P2}. Compare the received PNG with its baseline.");
        }
    }

    [Fact]
    public void Every_state_renders_at_96_and_144_dpi_in_both_themes()
    {
        var failures = UiThread.Run(theme =>
        {
            var problems = new List<string>();
            foreach (var preference in new[] { ThemePreference.Dark, ThemePreference.Light })
            {
                theme.Apply(preference);
                foreach (var state in GalleryStates.All)
                {
                    foreach (var scale in new[] { 1.0, 1.5 })
                    {
                        var png = GalleryWindow.Render(GalleryWindow.CreateViewModel(state), scale);
                        var frame = BitmapFrame.Create(new MemoryStream(png));
                        if (frame.PixelWidth != (int)Math.Round(420 * scale) || frame.PixelHeight < (int)Math.Round(560 * scale))
                        {
                            problems.Add($"{state.Name} {preference} {scale}x: {frame.PixelWidth}x{frame.PixelHeight}");
                        }
                    }
                }
            }

            theme.Apply(ThemePreference.Dark);
            return problems;
        });

        Assert.Empty(failures);
    }

    [Fact]
    public void Settings_and_first_run_pages_render()
    {
        var sizes = UiThread.Run(theme =>
        {
            theme.Apply(ThemePreference.Dark);
            return new[] { AppPage.Settings, AppPage.FirstRun }
                .Select(page => GalleryWindow.Render(GalleryWindow.CreateViewModel(GalleryStates.All[0], page), 1.0).Length)
                .ToArray();
        });

        Assert.All(sizes, size => Assert.True(size > 1000));
    }

    [Fact]
    public void Theme_switch_replaces_the_active_tokens()
    {
        var (light, dark) = UiThread.Run(theme =>
        {
            theme.Apply(ThemePreference.Light);
            var l = ((SolidColorBrush)Application.Current.FindResource("Brush.Window")).Color;
            theme.Apply(ThemePreference.Dark);
            var d = ((SolidColorBrush)Application.Current.FindResource("Brush.Window")).Color;
            return (l, d);
        });

        Assert.Equal(Color.FromRgb(0xF5, 0xF6, 0xF8), light);
        Assert.Equal(Color.FromRgb(0x0F, 0x11, 0x15), dark);
    }

    [Fact]
    public void High_contrast_tokens_cover_every_key()
    {
        var missing = UiThread.Run(_ =>
        {
            var dictionary = ThemeManager.BuildHighContrast();
            return ThemeManager.TokenKeys
                .Where(key => dictionary[$"Color.{key}"] is not Color || dictionary[$"Brush.{key}"] is not SolidColorBrush)
                .ToArray();
        });

        Assert.Empty(missing);
    }

    [Fact]
    public void App_icon_renders_every_ico_size()
    {
        var (ico, expectedLength) = UiThread.Run(_ =>
        {
            var frames = IconRenderer.IcoSizes.Select(size => (size, IconRenderer.EncodePng(IconRenderer.RenderAppIcon(size)))).ToList();
            return (IcoWriter.Write(frames), 6 + 16 * frames.Count + frames.Sum(f => f.Item2.Length));
        });

        using var icon = new System.Drawing.Icon(new MemoryStream(ico), 32, 32);

        Assert.Equal(32, icon.Width);
        Assert.Equal(expectedLength, ico.Length);
    }
}

public class CommandLineTests
{
    [Fact]
    public void Probe_console_with_ip_and_json()
    {
        var options = CommandLineOptions.Parse(["--probe", "--console", "--ip", "--json"]);

        Assert.Equal(new CommandLineOptions { Probe = true, Console = true, IncludePublicIp = true, Json = true }, options);
    }

    [Theory]
    [InlineData("astrill", Core.Model.VpnMode.Astrill)]
    [InlineData("TAILSCALE", Core.Model.VpnMode.Tailscale)]
    [InlineData("direct", Core.Model.VpnMode.Direct)]
    public void Mode_is_case_insensitive(string value, Core.Model.VpnMode expected)
    {
        Assert.Equal(expected, CommandLineOptions.Parse(["--mode", value]).Mode);
    }

    [Theory]
    [InlineData(new[] { "--mode" }, "--mode needs astrill, tailscale or direct (got \"\").")]
    [InlineData(new[] { "--mode", "wireguard" }, "--mode needs astrill, tailscale or direct (got \"wireguard\").")]
    [InlineData(new[] { "--probe", "--mode", "astrill" }, "Use either --probe or --mode, not both.")]
    [InlineData(new[] { "--gallery", "--probe" }, "--gallery can't be combined with --probe or --mode.")]
    [InlineData(new[] { "--evil" }, "Unknown option --evil.")]
    [InlineData(new[] { "--fix" }, "--fix requires --check-install.")]
    [InlineData(new[] { "--check-install", "--probe" }, "Choose one action at a time.")]
    [InlineData(new[] { "--check-install", "--uninstall-cleanup" }, "Choose one action at a time.")]
    public void Bad_arguments_report_why(string[] args, string error)
    {
        Assert.Equal(error, CommandLineOptions.Parse(args).Error);
    }

    [Fact]
    public void Installation_check_is_read_only_unless_fix_is_added()
    {
        Assert.Equal(new CommandLineOptions { CheckInstall = true }, CommandLineOptions.Parse(["--check-install"]));
        Assert.Equal(new CommandLineOptions { CheckInstall = true, Fix = true }, CommandLineOptions.Parse(["--check-install", "--fix"]));
    }

    [Fact]
    public void Logon_task_argument_starts_in_the_tray()
    {
        Assert.True(CommandLineOptions.Parse([Windows.Startup.ScheduledTaskManager.BackgroundArgument]).Background);
    }
}
