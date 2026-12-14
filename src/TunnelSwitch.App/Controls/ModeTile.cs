using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TunnelSwitch.App.Presentation;

namespace TunnelSwitch.App.Controls;

/// <summary>A mode selector that behaves like a radio button: one click switches.</summary>
[TemplatePart(Name = PulsePart, Type = typeof(FrameworkElement))]
public class ModeTile : Button
{
    private const string PulsePart = "PART_Pulse";

    public static readonly DependencyProperty AccentProperty = Register<Brush?>(nameof(Accent), null);
    public static readonly DependencyProperty TintProperty = Register<Brush?>(nameof(Tint), null);
    public static readonly DependencyProperty InkProperty = Register<Brush?>(nameof(Ink), null);
    public static readonly DependencyProperty GlyphProperty = Register<Geometry?>(nameof(Glyph), null);
    public static readonly DependencyProperty TitleProperty = Register(nameof(Title), "");
    public static readonly DependencyProperty SubtitleProperty = Register(nameof(Subtitle), "");
    public static readonly DependencyProperty HintProperty = Register(nameof(Hint), "");
    public static readonly DependencyProperty PillTextProperty = Register(nameof(PillText), "");
    public static readonly DependencyProperty IsBlockedProperty = Register(nameof(IsBlocked), false);

    public static readonly DependencyProperty TileStateProperty = DependencyProperty.Register(
        nameof(TileState), typeof(TileState), typeof(ModeTile),
        new FrameworkPropertyMetadata(TileState.Off, (d, _) => ((ModeTile)d).UpdatePulse()));

    private FrameworkElement? _pulse;

    static ModeTile()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ModeTile), new FrameworkPropertyMetadata(typeof(ModeTile)));
    }

    public Brush? Accent { get => (Brush?)GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    public Brush? Tint { get => (Brush?)GetValue(TintProperty); set => SetValue(TintProperty, value); }

    public Brush? Ink { get => (Brush?)GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public Geometry? Glyph { get => (Geometry?)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public string Subtitle { get => (string)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }

    public string Hint { get => (string)GetValue(HintProperty); set => SetValue(HintProperty, value); }

    public string PillText { get => (string)GetValue(PillTextProperty); set => SetValue(PillTextProperty, value); }

    public bool IsBlocked { get => (bool)GetValue(IsBlockedProperty); set => SetValue(IsBlockedProperty, value); }

    public TileState TileState { get => (TileState)GetValue(TileStateProperty); set => SetValue(TileStateProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _pulse = GetTemplateChild(PulsePart) as FrameworkElement;
        UpdatePulse();
    }

    private void UpdatePulse()
    {
        if (_pulse is null)
        {
            return;
        }

        if (TileState == TileState.Switching && Motion.IsEnabled)
        {
            var pulse = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(800))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            _pulse.BeginAnimation(OpacityProperty, pulse);
        }
        else
        {
            _pulse.BeginAnimation(OpacityProperty, null);
        }
    }

    private static DependencyProperty Register<T>(string name, T defaultValue) =>
        DependencyProperty.Register(name, typeof(T), typeof(ModeTile), new FrameworkPropertyMetadata(defaultValue));
}

/// <summary>16 px ring, 2 px stroke, one turn per second; static when Windows animations are off.</summary>
public class Spinner : Control
{
    private readonly RotateTransform _rotation = new();

    static Spinner()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(Spinner), new FrameworkPropertyMetadata(typeof(Spinner)));
    }

    public Spinner()
    {
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _rotation;
        IsVisibleChanged += (_, _) => Animate();
    }

    private void Animate()
    {
        if (IsVisible && Motion.IsEnabled)
        {
            _rotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            _rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        }
    }
}

public static class Motion
{
    /// <summary>Mirrors "Animation effects" in Windows settings.</summary>
    public static bool IsEnabled => SystemParameters.ClientAreaAnimation;
}
