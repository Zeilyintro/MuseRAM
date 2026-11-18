using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>
/// What a slider looks like: rail, filled part, the base-profile tick and the knob. The real
/// Track and Thumb sit on top, invisible, so snapping and drag maths stay exactly WPF's; this
/// layer only follows the value, springing to each new position instead of stepping.
/// </summary>
public sealed class SliderVisual : FrameworkElement
{
    /// <summary>Inset of the bar from the control edges; values map linearly between them.</summary>
    public const double KnobInset = 2;

    private const double RailHeight = 8;

    public static readonly DependencyProperty MinimumProperty = RegisterDouble(nameof(Minimum), 0, null);
    public static readonly DependencyProperty MaximumProperty = RegisterDouble(nameof(Maximum), 1, null);
    public static readonly DependencyProperty ValueProperty = RegisterDouble(nameof(Value), 0, OnValueChanged);
    public static readonly DependencyProperty DefaultValueProperty = RegisterDouble(nameof(DefaultValue), double.NaN, null);

    public static readonly DependencyProperty RailBrushProperty = RegisterBrush(nameof(RailBrush));
    public static readonly DependencyProperty FillBrushProperty = RegisterBrush(nameof(FillBrush));
    public static readonly DependencyProperty RingBrushProperty = RegisterBrush(nameof(RingBrush));
    public static readonly DependencyProperty TickBrushProperty = RegisterBrush(nameof(TickBrush));

    public static readonly DependencyProperty IsHotProperty = RegisterBool(nameof(IsHot));
    public static readonly DependencyProperty IsDraggingProperty = RegisterBool(nameof(IsDragging));

    /// <summary>Position actually drawn; animated toward <see cref="Value"/>.</summary>
    private static readonly DependencyProperty DisplayValueProperty = RegisterDouble("DisplayValue", double.NaN, null);

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double DefaultValue { get => (double)GetValue(DefaultValueProperty); set => SetValue(DefaultValueProperty, value); }
    public Brush RailBrush { get => (Brush)GetValue(RailBrushProperty); set => SetValue(RailBrushProperty, value); }
    public Brush FillBrush { get => (Brush)GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }
    public Brush RingBrush { get => (Brush)GetValue(RingBrushProperty); set => SetValue(RingBrushProperty, value); }
    public Brush TickBrush { get => (Brush)GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }
    public bool IsHot { get => (bool)GetValue(IsHotProperty); set => SetValue(IsHotProperty, value); }
    public bool IsDragging { get => (bool)GetValue(IsDraggingProperty); set => SetValue(IsDraggingProperty, value); }

    /// <summary>Knob centre for a value. Exposed for tests.</summary>
    public static double KnobX(double minimum, double maximum, double value, double width)
    {
        var travel = Math.Max(0, width - 2 * KnobInset);
        var fraction = maximum > minimum && !double.IsNaN(value) ? Math.Clamp((value - minimum) / (maximum - minimum), 0, 1) : 0;
        return KnobInset + fraction * travel;
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var visual = (SliderVisual)d;
        var target = (double)e.NewValue;
        var current = (double)visual.GetValue(DisplayValueProperty);
        if (double.IsNaN(current) || !visual.IsLoaded || !visual.IsVisible || !MotionPolicy.Current.IsEnabled)
        {
            visual.BeginAnimation(DisplayValueProperty, null);
            visual.SetValue(DisplayValueProperty, target);
            return;
        }
        // While dragging, follow tightly; otherwise (clicks, keys, loading a profile) spring
        // into place with a small overshoot, like the memory bars growing in.
        IEasingFunction ease = visual.IsDragging
            ? new CubicEase { EasingMode = EasingMode.EaseOut }
            : new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var duration = TimeSpan.FromMilliseconds(visual.IsDragging ? 110 : 340);
        visual.BeginAnimation(DisplayValueProperty, new DoubleAnimation(target, duration) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        if (width <= 2 * KnobInset + RailHeight) return;
        var middle = ActualHeight / 2;
        var shown = (double)GetValue(DisplayValueProperty);
        if (double.IsNaN(shown)) shown = Value;

        // A plain bar: no knob. Hovering or dragging thickens it slightly as feedback.
        var height = RailHeight + (IsDragging ? 4 : IsHot ? 2 : 0);
        var radius = height / 2;
        var rail = new Rect(KnobInset, middle - radius, width - 2 * KnobInset, height);
        drawingContext.DrawRoundedRectangle(RailBrush, null, rail, radius, radius);

        // The spring may overshoot a little; let the fill run just past the ends, never further.
        var travel = width - 2 * KnobInset;
        var range = Math.Max(1e-9, Maximum - Minimum);
        var end = Math.Clamp(KnobInset + (shown - Minimum) / range * travel, KnobInset, width - KnobInset);
        if (end > KnobInset + 0.5)
        {
            // Clip instead of shrinking the rounded rect, so an almost-empty bar never shows a dot.
            drawingContext.PushClip(new RectangleGeometry(new Rect(KnobInset, rail.Top, end - KnobInset, height)));
            drawingContext.DrawRoundedRectangle(FillBrush, null,
                new Rect(KnobInset, rail.Top, Math.Max(end - KnobInset, height), height), radius, radius);
            drawingContext.Pop();
        }

        if (!double.IsNaN(DefaultValue))
        {
            var tickX = Math.Clamp(KnobX(Minimum, Maximum, DefaultValue, width), KnobInset + 1.5, width - KnobInset - 1.5);
            drawingContext.PushOpacity(0.8);
            drawingContext.DrawRoundedRectangle(TickBrush, null, new Rect(tickX - 1.5, middle - radius - 4, 3, height + 8), 1.5, 1.5);
            drawingContext.Pop();
        }
    }

    private static DependencyProperty RegisterDouble(string name, double fallback, PropertyChangedCallback? changed) =>
        DependencyProperty.Register(name, typeof(double), typeof(SliderVisual),
            new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender, changed));

    private static DependencyProperty RegisterBrush(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(SliderVisual),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    private static DependencyProperty RegisterBool(string name) => DependencyProperty.Register(
        name, typeof(bool), typeof(SliderVisual),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
}
