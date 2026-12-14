using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using H.NotifyIcon;
using H.NotifyIcon.Core;
using TunnelSwitch.App.Presentation;

namespace TunnelSwitch.App.Shell;

/// <summary>The notification-area icon. Icons are rendered at runtime for the exact DPI.</summary>
public sealed class TrayIconController : IDisposable
{
    private readonly DispatcherTimer _blink;
    private TaskbarIcon? _icon;
    private System.Drawing.Icon? _current;
    private TrayView? _view;
    private bool _blinkOn;

    public TrayIconController()
    {
        _blink = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Normal, (_, _) =>
        {
            _blinkOn = !_blinkOn;
            Render();
        }, Dispatcher.CurrentDispatcher);
    }

    public void Create(ContextMenu menu, Action onClick)
    {
        _icon = new TaskbarIcon
        {
            ToolTipText = "Tunnel Switch",
            ContextMenu = menu,
            NoLeftClickDelay = true,
        };
        _icon.TrayLeftMouseUp += (_, _) => onClick();
        Render();
        _icon.ForceCreate(enablesEfficiencyMode: false);
    }

    public void Update(TrayView view)
    {
        if (view == _view)
        {
            return;
        }

        _view = view;
        if (_icon is not null)
        {
            _icon.ToolTipText = view.Tooltip;
        }

        if (view.SwitchingTo is not null && Controls.Motion.IsEnabled)
        {
            _blink.Start();
        }
        else
        {
            _blink.Stop();
            _blinkOn = false;
        }

        Render();
    }

    public void Notify(string title, string message, bool isError)
    {
        _icon?.ShowNotification(title, message, isError ? NotificationIcon.Error : NotificationIcon.Info);
    }

    public void Dispose()
    {
        _blink.Stop();
        _icon?.Dispose();
        _current?.Dispose();
    }

    public static TrayIconState StateFor(TrayView view, bool blinkOn, bool lightTaskbar)
    {
        var glyph = view.SwitchingTo ?? view.Glyph;
        var left = glyph == TrayGlyph.Astrill ? IconBranch.Full : IconBranch.Dim;
        var right = glyph == TrayGlyph.Tailscale ? IconBranch.Full : IconBranch.Dim;
        if (view.SwitchingTo is not null && !blinkOn)
        {
            left = right = IconBranch.Dim;
        }

        return new TrayIconState(left, right, glyph == TrayGlyph.Direct, view.NeedsAttention, lightTaskbar);
    }

    private void Render()
    {
        if (_icon is null)
        {
            return;
        }

        var view = _view ?? new TrayView(TrayGlyph.Direct, null, false, "Tunnel Switch");
        var scale = VisualTreeHelper.GetDpi(new DrawingVisual()).DpiScaleX;
        var size = Math.Max(16, (int)Math.Round(16 * scale));
        var state = StateFor(view, _blinkOn, ThemeManager.SystemUsesLightTaskbar());
        var png = IconRenderer.EncodePng(IconRenderer.RenderTray(size, state));
        var icon = new System.Drawing.Icon(new MemoryStream(IcoWriter.Write([(size, png)])));
        _icon.Icon = icon;
        _current?.Dispose();
        _current = icon;
    }
}
