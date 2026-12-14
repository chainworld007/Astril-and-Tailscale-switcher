using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TunnelSwitch.App.Shell;
using TunnelSwitch.App.ViewModels;
using TunnelSwitch.Windows.Shell;

namespace TunnelSwitch.App.Views;

public partial class MainWindow : Window
{
    private readonly ThemeManager? _theme;

    public MainWindow(MainViewModel viewModel, ThemeManager? theme = null)
    {
        InitializeComponent();
        DataContext = viewModel;
        _theme = theme;
        SourceInitialized += (_, _) => ApplyChrome();
        if (theme is not null)
        {
            theme.Changed += (_, _) => ApplyChrome();
        }

        UpdateTextMode(VisualTreeHelper.GetDpi(this));
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateTextMode(newDpi);
    }

    /// <summary>Display mode keeps text crisp at 100 %; Ideal reads better at higher scale factors.</summary>
    private void UpdateTextMode(DpiScale dpi) =>
        TextOptions.SetTextFormattingMode(this, dpi.DpiScaleX <= 1.0 ? TextFormattingMode.Display : TextFormattingMode.Ideal);

    private void ApplyChrome()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        WindowChromeInterop.UseRoundedCorners(handle);
        var dark = _theme?.IsDark ?? true;
        WindowChromeInterop.UseDarkFrame(handle, dark);
        if (TryFindResource("Color.BorderSubtle") is Color border)
        {
            WindowChromeInterop.SetBorderColor(handle, border.R, border.G, border.B);
        }
    }
}
