using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace MuseRAM.App;

public sealed class MemoryHistorySeries
{
    private readonly double[] _values;
    private int _next;

    public MemoryHistorySeries(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _values = new double[capacity];
    }

    public int Capacity => _values.Length;
    public int Count { get; private set; }

    public void Add(double value)
    {
        _values[_next] = Math.Clamp(value, 0, 100);
        _next = (_next + 1) % Capacity;
        if (Count < Capacity) Count++;
    }

    public double GetChronologicalValue(int index)
    {
        if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        var start = Count == Capacity ? _next : 0;
        return _values[(start + index) % Capacity];
    }
}

/// <summary>
/// Rolling bar chart of memory load. New samples slide in from the right; hovering a bar
/// highlights its column and shows when it was taken, the load and the free memory.
/// </summary>
public sealed class MemoryHistoryChart : HoverChart
{
    public const int SampleCapacity = 20;
    private const double BarGapRatio = 0.32;
    private static readonly DashStyle GridDashStyle = CreateGridDashStyle();

    private readonly MemoryHistorySeries _samples = new(SampleCapacity);
    private readonly Queue<(DateTime Time, ulong AvailableBytes)> _details = new();
    // The sample that just scrolled out, drawn at slot -1 while the new one slides in.
    private double? _evicted;

    public static readonly DependencyProperty BarBrushProperty = RegisterBrush<MemoryHistoryChart>(nameof(BarBrush));
    public static readonly DependencyProperty ActiveBarBrushProperty = RegisterBrush<MemoryHistoryChart>(nameof(ActiveBarBrush));
    public static readonly DependencyProperty GridBrushProperty = RegisterBrush<MemoryHistoryChart>(nameof(GridBrush));
    public static readonly DependencyProperty CursorBrushProperty = RegisterBrush<MemoryHistoryChart>(nameof(CursorBrush));
    public static readonly DependencyProperty LoadLabelProperty = RegisterText<MemoryHistoryChart>(nameof(LoadLabel));
    public static readonly DependencyProperty AvailableLabelProperty = RegisterText<MemoryHistoryChart>(nameof(AvailableLabel));

    // 1 right after a sample arrives (everything one slot to the right), easing to 0.
    private static readonly DependencyProperty ShiftProperty = DependencyProperty.Register(
        "Shift", typeof(double), typeof(MemoryHistoryChart),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush BarBrush { get => (Brush)GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }
    public Brush ActiveBarBrush { get => (Brush)GetValue(ActiveBarBrushProperty); set => SetValue(ActiveBarBrushProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush CursorBrush { get => (Brush)GetValue(CursorBrushProperty); set => SetValue(CursorBrushProperty, value); }
    public string LoadLabel { get => (string)GetValue(LoadLabelProperty); set => SetValue(LoadLabelProperty, value); }
    public string AvailableLabel { get => (string)GetValue(AvailableLabelProperty); set => SetValue(AvailableLabelProperty, value); }

    public void AddSample(double loadPercent) => AddSample(loadPercent, 0);

    public void AddSample(double loadPercent, ulong availableBytes)
    {
        _evicted = _samples.Count == SampleCapacity ? _samples.GetChronologicalValue(0) : null;
        _samples.Add(loadPercent);
        _details.Enqueue((DateTime.Now, availableBytes));
        while (_details.Count > _samples.Count) _details.Dequeue();

        if (MotionPolicy.Current.IsEnabled && IsLoaded && IsVisible)
        {
            BeginAnimation(ShiftProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            BeginAnimation(ShiftProperty, null);
            SetValue(ShiftProperty, 0d);
            _evicted = null;
        }
        InvalidateVisual();
        RefreshHover();
    }

    /// <summary>Slot geometry shared by drawing and hit testing.</summary>
    public static (double Step, double BarWidth, double Inset) Slots(double width)
    {
        var step = width / SampleCapacity;
        var barWidth = Math.Max(3, step * (1 - BarGapRatio));
        return (step, barWidth, (step - barWidth) / 2);
    }

    /// <summary>Index of the sample under <paramref name="x"/>, or -1 for an empty slot.</summary>
    public static int SampleAt(double x, double width, int count)
    {
        if (count <= 0 || !(width > 0) || x < 0 || x >= width) return -1;
        var slot = (int)(x / (width / SampleCapacity));
        var index = slot - (SampleCapacity - count);
        return index >= 0 && index < count ? index : -1;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 1 || height <= 1) return;
        drawingContext.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(RenderSize));
        // Clip the bars (the one sliding out on the left) but not the tooltip, which is a child.
        drawingContext.PushClip(new RectangleGeometry(new Rect(RenderSize)));

        var gridPen = new Pen(GridBrush, 1) { DashStyle = GridDashStyle };
        for (var line = 1; line < 4; line++)
        {
            var y = Math.Round(height * line / 4) + 0.5;
            drawingContext.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }

        var (step, barWidth, inset) = Slots(width);
        var shift = (double)GetValue(ShiftProperty);
        var count = _samples.Count;
        var firstSlot = SampleCapacity - count;
        var hover = HoverIndex;

        // Column highlight behind the hovered bar.
        if (hover >= 0 && hover < count)
            drawingContext.DrawRoundedRectangle(CursorBrush, null, new Rect((firstSlot + hover) * step + 1, 0, step - 2, height), 6, 6);

        if (_evicted is { } old && shift > 0)
            DrawBar(drawingContext, (firstSlot - 1 + shift) * step + inset, barWidth, height, old, BarBrush);

        for (var index = 0; index < count; index++)
        {
            var latest = index == count - 1;
            var x = (firstSlot + index + shift) * step + inset;
            // The newest bar grows while it slides in.
            var grow = latest ? 1 - shift : 1;
            DrawBar(drawingContext, x, barWidth, height, _samples.GetChronologicalValue(index) * grow,
                latest || index == hover ? ActiveBarBrush : BarBrush);
        }
        drawingContext.Pop();
    }

    protected override (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position)
    {
        var count = _samples.Count;
        var index = SampleAt(position.X, ActualWidth, count);
        if (index < 0) return null;
        var detail = _details.ElementAtOrDefault(index);
        var value = _samples.GetChronologicalValue(index);
        var rows = new List<ChartTooltipRow> { new(ActiveBarBrush, LoadLabel, $"{value:0}%") };
        if (detail.AvailableBytes > 0)
            rows.Add(new ChartTooltipRow(BarBrush, AvailableLabel, DisplayFormat.Bytes(detail.AvailableBytes)));
        var (step, _, _) = Slots(ActualWidth);
        var slotRight = (SampleCapacity - count + index + 1) * step;
        var barTop = ActualHeight * (1 - value / 100);
        var anchor = new Point(slotRight - 6, Math.Clamp(barTop, 24, ActualHeight - 24));
        var title = detail.Time == default ? null : detail.Time.ToString("HH:mm:ss");
        return (index, title, rows, anchor);
    }

    private static void DrawBar(DrawingContext context, double x, double width, double height, double percent, Brush brush)
    {
        var barHeight = Math.Max(0, height * Math.Clamp(percent, 0, 100) / 100);
        if (barHeight < 0.5) return;
        var radius = Math.Min(Math.Min(6, width / 2), barHeight);
        var top = height - barHeight;
        // Rounded top, square base: the bars stand on the axis.
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            stream.BeginFigure(new Point(x, height), true, true);
            stream.LineTo(new Point(x, top + radius), false, false);
            stream.ArcTo(new Point(x + radius, top), new System.Windows.Size(radius, radius), 0, false, SweepDirection.Clockwise, false, false);
            stream.LineTo(new Point(x + width - radius, top), false, false);
            stream.ArcTo(new Point(x + width, top + radius), new System.Windows.Size(radius, radius), 0, false, SweepDirection.Clockwise, false, false);
            stream.LineTo(new Point(x + width, height), false, false);
        }
        geometry.Freeze();
        context.DrawGeometry(brush, null, geometry);
    }

    private static DashStyle CreateGridDashStyle()
    {
        var style = new DashStyle(new DoubleCollection { 3, 5 }, 0);
        style.Freeze();
        return style;
    }
}
