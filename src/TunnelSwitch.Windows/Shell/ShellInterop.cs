using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace TunnelSwitch.Windows.Shell;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;
}

public enum TaskbarEdge
{
    Bottom,
    Top,
    Left,
    Right,
}

public readonly record struct MonitorArea(PixelRect Monitor, PixelRect Work, uint Dpi);

public static class TrayPlacement
{
    public static MonitorArea MonitorAtCursor()
    {
        PInvoke.GetCursorPos(out var point);
        var monitor = PInvoke.MonitorFromPoint(point, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        PInvoke.GetMonitorInfo(monitor, ref info);
        var dpi = PInvoke.GetDpiForMonitor(monitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out var dpiX, out _).Succeeded ? dpiX : 96u;
        return new MonitorArea(ToRect(info.rcMonitor), ToRect(info.rcWork), dpi);
    }

    public static TaskbarEdge FindTaskbarEdge(PixelRect monitor, PixelRect work)
    {
        var bottom = monitor.Bottom - work.Bottom;
        var top = work.Top - monitor.Top;
        var left = work.Left - monitor.Left;
        var right = monitor.Right - work.Right;
        var max = Math.Max(Math.Max(bottom, top), Math.Max(left, right));
        if (max == top && top > 0) return TaskbarEdge.Top;
        if (max == left && left > 0) return TaskbarEdge.Left;
        if (max == right && right > 0) return TaskbarEdge.Right;
        return TaskbarEdge.Bottom;
    }

    /// <summary>Places a popup of the given pixel size in the work-area corner next to the tray, clamped inside the work area.</summary>
    public static (int X, int Y) PlacePopup(MonitorArea area, int width, int height, int margin)
    {
        var work = area.Work;
        var edge = FindTaskbarEdge(area.Monitor, work);
        var x = edge == TaskbarEdge.Left ? work.Left + margin : work.Right - width - margin;
        var y = edge == TaskbarEdge.Top ? work.Top + margin : work.Bottom - height - margin;
        x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - width));
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - height));
        return (x, y);
    }

    private static PixelRect ToRect(RECT rect) => new(rect.left, rect.top, rect.right, rect.bottom);
}

public static unsafe class WindowChromeInterop
{
    public static void UseRoundedCorners(nint hwnd)
    {
        var preference = 2;
        PInvoke.DwmSetWindowAttribute((HWND)hwnd, DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE, &preference, sizeof(int));
    }

    public static void SetBorderColor(nint hwnd, byte red, byte green, byte blue)
    {
        var colorRef = (uint)(red | (green << 8) | (blue << 16));
        PInvoke.DwmSetWindowAttribute((HWND)hwnd, DWMWINDOWATTRIBUTE.DWMWA_BORDER_COLOR, &colorRef, sizeof(uint));
    }

    public static void UseDarkFrame(nint hwnd, bool dark)
    {
        var value = dark ? 1 : 0;
        PInvoke.DwmSetWindowAttribute((HWND)hwnd, DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE, &value, sizeof(int));
    }
}

public static class ConsoleAttach
{
    private const uint AttachParentProcess = 0xFFFFFFFF;

    public static bool ToParent() => PInvoke.AttachConsole(AttachParentProcess);
}
