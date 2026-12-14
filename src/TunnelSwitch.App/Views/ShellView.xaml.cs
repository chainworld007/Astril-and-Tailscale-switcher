using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TunnelSwitch.App.Controls;
using TunnelSwitch.App.ViewModels;

namespace TunnelSwitch.App.Views;

/// <summary>Title bar plus the page area. Settings and first-run slide in as pages inside the same window.</summary>
public partial class ShellView : UserControl
{
    private MainViewModel? _viewModel;

    public ShellView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PageChanged -= OnPageChanged;
        }

        _viewModel = e.NewValue as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PageChanged += OnPageChanged;
            ShowPage(_viewModel.CurrentPage, animate: false);
        }
    }

    private void OnPageChanged(object? sender, AppPage page) => ShowPage(page, animate: true);

    private void ShowPage(AppPage page, bool animate)
    {
        if (_viewModel is null)
        {
            return;
        }

        PageHost.Content = page switch
        {
            AppPage.Settings => new SettingsView { DataContext = _viewModel.SettingsPage },
            AppPage.FirstRun => new FirstRunView { DataContext = _viewModel.SettingsPage },
            _ => new HomeView { DataContext = _viewModel },
        };

        if (!animate || !Motion.IsEnabled)
        {
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(320);
        var from = page == AppPage.Home ? -32 : 32;
        PageOffset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, 0, duration) { EasingFunction = ease });
        PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
    }

    private void OnMinimize(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window)
        {
            window.WindowState = WindowState.Minimized;
        }
    }
}
