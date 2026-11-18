using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;
using MediaFlowDirection = System.Windows.FlowDirection;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>
/// Half-ring memory chart in three rounded segments: memory MuseRAM can work on, other memory
/// in use, and free memory. Segment lengths ease to new values; hovering a segment lifts it and
/// shows the breakdown.
/// </summary>
public sealed class MemoryRadialChart : HoverChart
{
    public const int ProcessableSegment = 0;
    public const int OtherUsedSegment = 1;
    public const int AvailableSegment = 2;

    public static readonly DependencyProperty TotalBytesProperty = RegisterBytes(nameof(TotalBytes));
    public static readonly DependencyProperty UsedBytesProperty = RegisterBytes(nameof(UsedBytes));
    public static readonly DependencyProperty ProcessableBytesProperty = RegisterBytes(nameof(ProcessableBytes));

    public static readonly DependencyProperty CaptionProperty = RegisterText<MemoryRadialChart>(nameof(Caption));
    public static readonly DependencyProperty ProcessableLabelProperty = RegisterText<MemoryRadialChart>(nameof(ProcessableLabel));
    public static readonly DependencyProperty OtherUsedLabelProperty = RegisterText<MemoryRadialChart>(nameof(OtherUsedLabel));
    public static readonly DependencyProperty AvailableLabelProperty = RegisterText<MemoryRadialChart>(nameof(AvailableLabel));

    public static readonly DependencyProperty PrimaryBrushProperty = RegisterBrush<MemoryRadialChart>(nameof(PrimaryBrush));
    public static readonly DependencyProperty SecondaryBrushProperty = RegisterBrush<MemoryRadialChart>(nameof(SecondaryBrush));
    public static readonly DependencyProperty TrackBrushProperty = RegisterBrush<MemoryRadialChart>(nameof(TrackBrush));
    public static readonly DependencyProperty TextBrushProperty = RegisterBrush<MemoryRadialChart>(nameof(TextBrush));
    public static readonly DependencyProperty MutedBrushProperty = RegisterBrush<MemoryRadialChart>(nameof(MutedBrush));

    // Fractions of the ring actually drawn; they trail the byte values through an animation.
    private static readonly DependencyProperty ShownProcessableProperty = RegisterFraction("ShownProcessable");
    private static readonly DependencyProperty ShownUsedProperty = RegisterFraction("ShownUsed");

    public double TotalBytes { get => (double)GetValue(TotalBytesProperty); set => SetValue(TotalBytesProperty, value); }
    public double UsedBytes { get => (double)GetValue(UsedBytesProperty); set => SetValue(UsedBytesProperty, value); }
    public double ProcessableBytes { get => (double)GetValue(ProcessableBytesProperty); set => SetValue(ProcessableBytesProperty, value); }
    public string Caption { get => (string)GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }
    public string ProcessableLabel { get => (string)GetValue(ProcessableLabelProperty); set => SetValue(ProcessableLabelProperty, value); }
    public string OtherUsedLabel { get => (string)GetValue(OtherUsedLabelProperty); set => SetValue(OtherUsedLabelProperty, value); }
    public string AvailableLabel { get => (string)GetValue(AvailableLabelProperty); set => SetValue(AvailableLabelProperty, value); }
    public Brush PrimaryBrush { get => (Brush)GetValue(PrimaryBrushProperty); set => SetValue(PrimaryBrushProperty, value); }
    public Brush SecondaryBrush { get => (Brush)GetValue(SecondaryBrushProperty); set => SetValue(SecondaryBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedBrush { get => (Brush)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }

    /// <summary>
    /// Splits memory into the three ring fractions. Processable memory is part of used memory,
    /// so it is capped by it; everything is clamped to 0..1.
    /// </summary>
    public static (double Processable, double Used) Fractions(double total, double used, double processable)
    {
        if (!(total > 0)) return (0, 0);
        var usedFraction = Math.Clamp(used / total, 0, 1);
        var processableFraction = Math.Clamp(processable / total, 0, usedFraction);
        return (processableFraction, usedFraction);
    }

    /// <summary>Maps a point to a segment, or -1 when it is not on the ring.</summary>
    /// <summary>Smallest arc (radians) a non-empty part is drawn with, so a few hundred MB never vanish.</summary>
    public const double MinimumSweep = 0.05;

    /// <summary>Gap between parts in radians, enough room for the round caps.</summary>
    public static double Gap(double radius, double thickness) => (thickness + 4) / radius;

    /// <summary>
    /// Where the processable and the other-used parts end, in radians from the ring's left end.
    /// Proportional, except that any non-empty part keeps at least <see cref="MinimumSweep"/>
    /// beside its gaps; otherwise a small part is swallowed by the gap and disappears.
    /// </summary>
    public static (double ProcessableEnd, double UsedEnd) Boundaries(double processable, double used, double gap)
    {
        var hasProcessable = processable > 0;
        var hasOther = used - processable > 1e-9;
        var hasAvailable = used < 1 - 1e-9;
        var processableEnd = processable * Math.PI;
        var usedEnd = used * Math.PI;
        if (hasProcessable) processableEnd = Math.Max(processableEnd, MinimumSweep + gap / 2);
        var otherStart = hasProcessable ? processableEnd + gap / 2 : 0;
        if (hasOther) usedEnd = Math.Max(usedEnd, otherStart + MinimumSweep + (hasAvailable ? gap / 2 : 0));
        else usedEnd = processableEnd;
        if (hasAvailable)
        {
            var limit = Math.PI - gap / 2 - MinimumSweep;
            if (usedEnd > limit)
            {
                var shift = usedEnd - limit;
                usedEnd = limit;
                if (hasOther && hasProcessable) processableEnd = Math.Max(MinimumSweep + gap / 2, processableEnd - shift);
                else if (!hasOther) processableEnd = usedEnd;
            }
        }
        return (Math.Min(processableEnd, usedEnd), usedEnd);
    }

    public static int SegmentAt(Point point, Point center, double radius, double thickness, double processable, double used)
    {
        var dx = point.X - center.X;
        var dy = center.Y - point.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var slack = thickness / 2 + 6;
        if (distance < radius - slack || distance > radius + slack || dy < -thickness / 2) return -1;
        var angle = Math.Atan2(Math.Max(0, dy), dx); // 0 (right) .. PI (left)
        var fromLeft = Math.PI - angle;
        // Same boundaries as drawn, so even a minimum-length part can be hovered.
        var (processableEnd, usedEnd) = Boundaries(processable, used, Gap(radius, thickness));
        return processable > 0 && fromLeft < processableEnd ? ProcessableSegment
            : fromLeft < usedEnd ? OtherUsedSegment
            : AvailableSegment;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var layout = Layout();
        if (layout is null) return;
        var (center, radius, thickness) = layout.Value;
        var processable = (double)GetValue(ShownProcessableProperty);
        var used = Math.Max(processable, (double)GetValue(ShownUsedProperty));
        var hover = HoverIndex;

        // Transparent hit area so hovering anywhere in the chart is tracked.
        drawingContext.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));

        var gap = Gap(radius, thickness);
        var (processableEnd, usedEnd) = Boundaries(processable, used, gap);
        var segments = new[]
        {
            (Start: 0d, End: processableEnd, Brush: PrimaryBrush),
            (Start: processableEnd, End: usedEnd, Brush: SecondaryBrush),
            (Start: usedEnd, End: Math.PI, Brush: TrackBrush)
        };
        for (var index = 0; index < segments.Length; index++)
        {
            var (start, end, brush) = segments[index];
            var startAngle = start + (index > 0 && start > 0 ? gap / 2 : 0);
            var endAngle = end - (index < segments.Length - 1 && end < Math.PI ? gap / 2 : 0);
            if (endAngle - startAngle < 0.001) continue;
            var lifted = hover == index;
            var dimmed = hover >= 0 && !lifted;
            if (dimmed) drawingContext.PushOpacity(0.45);
            DrawArc(drawingContext, center, radius, lifted ? thickness + 5 : thickness, startAngle, endAngle, brush);
            if (dimmed) drawingContext.Pop();
        }

        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var percent = (int)Math.Round(used * 100);
        var value = Text($"{percent}%", Math.Clamp(radius * 0.32, 22, 34), FontWeights.Bold, TextBrush, pixelsPerDip);
        var caption = Text(Caption, 12.5, FontWeights.Normal, MutedBrush, pixelsPerDip);
        var captionTop = center.Y - caption.Height - 2;
        drawingContext.DrawText(value, new Point(center.X - value.Width / 2, captionTop - value.Height + 4));
        drawingContext.DrawText(caption, new Point(center.X - caption.Width / 2, captionTop));
    }

    protected override (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position)
    {
        var layout = Layout();
        if (layout is null || !(TotalBytes > 0)) return null;
        var (center, radius, thickness) = layout.Value;
        var (processable, used) = Fractions(TotalBytes, UsedBytes, ProcessableBytes);
        var segment = SegmentAt(position, center, radius, thickness, processable, used);
        if (segment < 0) return null;
        var processableBytes = Math.Max(0, Math.Min(ProcessableBytes, UsedBytes));
        var otherBytes = Math.Max(0, UsedBytes - processableBytes);
        var availableBytes = Math.Max(0, TotalBytes - UsedBytes);
        string Value(double bytes) => $"{DisplayFormat.Bytes((ulong)bytes)} · {bytes / TotalBytes * 100:0}%";
        // Every part stays listed; the hovered one is highlighted and the rest dimmed.
        var rows = new List<ChartTooltipRow>
        {
            new(PrimaryBrush, ProcessableLabel, Value(processableBytes), segment == ProcessableSegment),
            new(SecondaryBrush, OtherUsedLabel, Value(otherBytes), segment == OtherUsedSegment),
            new(TrackBrush, AvailableLabel, Value(availableBytes), segment == AvailableSegment)
        };
        return (segment, $"{Caption} · {DisplayFormat.Bytes((ulong)TotalBytes)}", rows, null);
    }

    private (Point Center, double Radius, double Thickness)? Layout()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 40 || height < 30) return null;
        var thickness = Math.Clamp(Math.Min(width, height * 2) * 0.085, 14, 24);
        var radius = Math.Min(width / 2 - thickness / 2 - 8, height - thickness / 2 - 8);
        if (radius < thickness) return null;
        // The drawn shape spans radius + thickness vertically (round caps reach below the centre).
        var center = new Point(width / 2, (height - (radius + thickness)) / 2 + radius + thickness / 2);
        return (center, radius, thickness);
    }

    /// <summary>Draws an arc measured from the left end (0) to the right end (PI) over the top.</summary>
    private static void DrawArc(DrawingContext context, Point center, double radius, double thickness, double startAngle, double endAngle, Brush brush)
    {
        static Point At(Point c, double r, double a) => new(c.X - r * Math.Cos(a), c.Y - r * Math.Sin(a));
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            stream.BeginFigure(At(center, radius, startAngle), false, false);
            stream.ArcTo(At(center, radius, endAngle), new Size(radius, radius), 0, endAngle - startAngle > Math.PI, SweepDirection.Clockwise, true, false);
        }
        geometry.Freeze();
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        context.DrawGeometry(null, pen, geometry);
    }

    private static FormattedText Text(string text, double size, FontWeight weight, Brush brush, double pixelsPerDip) => new(
        text ?? string.Empty,
        CultureInfo.CurrentUICulture,
        MediaFlowDirection.LeftToRight,
        new Typeface(UiFont.Family, FontStyles.Normal, weight, FontStretches.Normal),
        size,
        brush,
        pixelsPerDip);

    private static void OnBytesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var chart = (MemoryRadialChart)d;
        var (processable, used) = Fractions(chart.TotalBytes, chart.UsedBytes, chart.ProcessableBytes);
        chart.Ease(ShownProcessableProperty, processable);
        chart.Ease(ShownUsedProperty, used);
    }

    private void Ease(DependencyProperty property, double to)
    {
        // Hidden (tray, other page): jump. A 600 ms ease every 3 s otherwise keeps the render
        // loop busy in the background and the working set creeping up.
        if (!MotionPolicy.Current.IsEnabled || !IsLoaded || !IsVisible)
        {
            BeginAnimation(property, null);
            SetValue(property, to);
            return;
        }
        BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private static DependencyProperty RegisterBytes(string name) => DependencyProperty.Register(
        name, typeof(double), typeof(MemoryRadialChart),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender, OnBytesChanged));

    private static DependencyProperty RegisterFraction(string name) => DependencyProperty.Register(
        name, typeof(double), typeof(MemoryRadialChart),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
}
