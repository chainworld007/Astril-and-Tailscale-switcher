using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TunnelSwitch.App.Shell;

public enum IconBranch
{
    Full,
    Dim,
}

/// <summary>Which branches are lit, whether the pivot is hollow, and whether the attention dot shows.</summary>
public readonly record struct TrayIconState(IconBranch Left, IconBranch Right, bool HollowPivot, bool Attention, bool LightTaskbar);

/// <summary>
/// Draws the "junction" icon from section 8: one stem splitting into an orange branch (Astrill) and a
/// blue branch (Tailscale). The 256 master is used down to 32 px; smaller sizes use the hand-tuned
/// 16-unit grid so the shapes land on whole pixels.
/// </summary>
public static class IconRenderer
{
    public static readonly int[] IcoSizes = [16, 20, 24, 32, 40, 48, 64, 256];

    private static readonly Color Orange = Color.FromRgb(0xFF, 0x8A, 0x3D);
    private static readonly Color Blue = Color.FromRgb(0x4C, 0x9A, 0xFF);
    private static readonly Color Light = Color.FromRgb(0xF2, 0xF4, 0xF8);
    private static readonly Color Ink = Color.FromRgb(0x0F, 0x11, 0x15);
    private static readonly Color Dark = Color.FromRgb(0x14, 0x17, 0x1C);
    private static readonly Color Red = Color.FromRgb(0xFF, 0x5C, 0x6A);

    public static BitmapSource RenderAppIcon(int size) =>
        Render(size, dc =>
        {
            if (size >= 32)
            {
                DrawMaster(dc, size);
            }
            else
            {
                DrawSmallTile(dc, size);
            }
        });

    public static BitmapSource RenderTray(int size, TrayIconState state) =>
        Render(size, dc => DrawSmall(dc, size / 16.0, state));

    public static byte[] EncodePng(BitmapSource bitmap)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static BitmapSource Render(int size, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetEdgeMode(visual, EdgeMode.Unspecified);
        using (var dc = visual.RenderOpen())
        {
            draw(dc);
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void DrawMaster(DrawingContext dc, int size)
    {
        var s = size / 256.0;
        dc.PushTransform(new ScaleTransform(s, s));

        var tile = new LinearGradientBrush(Color.FromRgb(0x23, 0x29, 0x36), Ink, 90);
        dc.DrawRoundedRectangle(tile, null, new Rect(16, 16, 224, 224), 56, 56);
        var highlight = new LinearGradientBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF), Color.FromArgb(0, 0xFF, 0xFF, 0xFF), 90);
        dc.DrawRoundedRectangle(highlight, null, new Rect(16, 16, 224, 112), 56, 56);

        var stem = RoundPen(Light, 20);
        dc.DrawLine(stem, new Point(128, 204), new Point(128, 148));
        dc.DrawGeometry(null, RoundPen(Orange, 20), Geometry.Parse("M128,148 C128,108 76,112 76,72"));
        dc.DrawGeometry(null, RoundPen(Blue, 20), Geometry.Parse("M128,148 C128,108 180,112 180,72"));
        dc.DrawEllipse(Brush(Orange), null, new Point(76, 60), 18, 18);
        dc.DrawEllipse(Brush(Blue), null, new Point(180, 60), 18, 18);
        dc.DrawEllipse(Brush(Light), null, new Point(128, 148), 18, 18);
        dc.DrawEllipse(Brush(Ink), null, new Point(128, 148), 7, 7);
        dc.Pop();
    }

    private static void DrawSmallTile(DrawingContext dc, int size)
    {
        var radius = size / 4.0;
        dc.DrawRoundedRectangle(Brush(Color.FromRgb(0x1C, 0x21, 0x2B)), null, new Rect(0, 0, size, size), radius, radius);
        var inset = size / 16.0 * 1.5;
        var scale = (size - 2 * inset) / 16.0;
        dc.PushTransform(new TranslateTransform(inset, inset));
        DrawSmall(dc, scale, new TrayIconState(IconBranch.Full, IconBranch.Full, false, false, false));
        dc.Pop();
    }

    private static void DrawSmall(DrawingContext dc, double scale, TrayIconState state)
    {
        dc.PushTransform(new ScaleTransform(scale, scale));
        var stemColor = state.LightTaskbar ? Dark : Light;
        var left = state.Left == IconBranch.Full ? Orange : WithAlpha(Orange, 0.35);
        var right = state.Right == IconBranch.Full ? Blue : WithAlpha(Blue, 0.35);

        dc.DrawLine(new Pen(Brush(stemColor), 2), new Point(8, 9), new Point(8, 14.5));
        dc.DrawGeometry(null, RoundPen(left, 2), Geometry.Parse("M8,9 C8,6.5 3,6 3,3"));
        dc.DrawGeometry(null, RoundPen(right, 2), Geometry.Parse("M8,9 C8,6.5 13,6 13,3"));
        dc.DrawEllipse(Brush(left), null, new Point(3, 3), 2, 2);
        dc.DrawEllipse(Brush(right), null, new Point(13, 3), 2, 2);

        if (state.HollowPivot)
        {
            dc.DrawEllipse(null, new Pen(Brush(stemColor), 1), new Point(8, 9), 1.5, 1.5);
        }
        else
        {
            dc.DrawEllipse(Brush(stemColor), null, new Point(8, 9), 2, 2);
        }

        if (state.Attention)
        {
            dc.DrawEllipse(Brush(Red), new Pen(Brush(state.LightTaskbar ? Colors.White : Ink), 0.75), new Point(13, 13), 2.6, 2.6);
        }

        dc.Pop();
    }

    private static Pen RoundPen(Color color, double thickness)
    {
        var pen = new Pen(Brush(color), thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static SolidColorBrush Brush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B);
}

/// <summary>Packs PNG frames into a .ico file (PNG-compressed entries, supported since Windows Vista).</summary>
public static class IcoWriter
{
    public static byte[] Write(IReadOnlyList<(int Size, byte[] Png)> frames)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)frames.Count);

        var offset = 6 + 16 * frames.Count;
        foreach (var (size, png) in frames)
        {
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write((ushort)1);
            writer.Write((ushort)32);
            writer.Write(png.Length);
            writer.Write(offset);
            offset += png.Length;
        }

        foreach (var (_, png) in frames)
        {
            writer.Write(png);
        }

        writer.Flush();
        return stream.ToArray();
    }
}
