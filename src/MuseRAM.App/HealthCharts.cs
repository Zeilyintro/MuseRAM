using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using MuseRAM.Core;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Pen = System.Windows.Media.Pen;
using SystemFonts = System.Windows.SystemFonts;
using MediaFlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MuseRAM.App;

internal static class HealthChartText
{
    public static FormattedText Format(Visual visual, FrameworkElement owner, string text, Brush brush, double size, bool semiBold = false) => new(
        text,
        CultureInfo.CurrentUICulture,
        MediaFlowDirection.LeftToRight,
        new Typeface(
            owner.TryFindResource("UiFontFamily") as FontFamily ?? SystemFonts.MessageFontFamily,
            FontStyles.Normal,
            semiBold ? FontWeights.SemiBold : FontWeights.Normal,
            FontStretches.Normal),
        size,
        brush,
        VisualTreeHelper.GetDpi(visual).PixelsPerDip);
}

public enum HealthHeatMetric
{
    Average,
    Peak,
    Commit
}

/// <summary>
/// Memory load per clock hour, one row for every day of the range, drawn as a contribution-style
/// grid: square cells in four steps of one hue (calm → tight) and a filled neutral square where
/// the hour was not recorded; hours still to come are left blank. Hovering a cell shows a card
/// with the hour's average and peak load, commit and the app that held the most memory.
/// </summary>
public sealed class HealthHeatStrip : HoverChart
{
    private const double LabelWidth = 46;
    private const double AxisHeight = 20;
    private const double Gap = 4;
    private const double MaxCell = 18;
    private const double MinCell = 8;

    /// <summary>Opacity of each step, shared with the legend so both always match.</summary>
    public static readonly double[] LevelOpacity = { 0.28, 0.5, 0.75, 1 };

    public static readonly DependencyProperty MetricProperty = DependencyProperty.Register(
        nameof(Metric), typeof(HealthHeatMetric), typeof(HealthHeatStrip),
        new FrameworkPropertyMetadata(HealthHeatMetric.Average, FrameworkPropertyMetadataOptions.AffectsRender, (owner, _) => ((HealthHeatStrip)owner).RefreshHover()));
    public static readonly DependencyProperty DaysProperty = DependencyProperty.Register(
        nameof(Days), typeof(IReadOnlyList<HealthHeatDay>), typeof(HealthHeatStrip),
        new FrameworkPropertyMetadata(Array.Empty<HealthHeatDay>(), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CellBrushProperty = RegisterBrush<HealthHeatStrip>(nameof(CellBrush));
    public static readonly DependencyProperty EmptyBrushProperty = RegisterBrush<HealthHeatStrip>(nameof(EmptyBrush));
    public static readonly DependencyProperty LabelBrushProperty = RegisterBrush<HealthHeatStrip>(nameof(LabelBrush));
    public static readonly DependencyProperty HighlightBrushProperty = RegisterBrush<HealthHeatStrip>(nameof(HighlightBrush));
    /// <summary>Card title: {0} date, {1} hour start, {2} hour end.</summary>
    public static readonly DependencyProperty TitleFormatProperty = RegisterText<HealthHeatStrip>(nameof(TitleFormat));
    public static readonly DependencyProperty AverageLabelProperty = RegisterText<HealthHeatStrip>(nameof(AverageLabel));
    public static readonly DependencyProperty PeakLabelProperty = RegisterText<HealthHeatStrip>(nameof(PeakLabel));
    public static readonly DependencyProperty CommitLabelProperty = RegisterText<HealthHeatStrip>(nameof(CommitLabel));
    public static readonly DependencyProperty TopAppLabelProperty = RegisterText<HealthHeatStrip>(nameof(TopAppLabel));
    public static readonly DependencyProperty NoDataLabelProperty = RegisterText<HealthHeatStrip>(nameof(NoDataLabel));

    public IReadOnlyList<HealthHeatDay> Days { get => (IReadOnlyList<HealthHeatDay>)GetValue(DaysProperty); set => SetValue(DaysProperty, value); }
    /// <summary>Which hourly figure the colour shows; the hover card always lists all three.</summary>
    public HealthHeatMetric Metric { get => (HealthHeatMetric)GetValue(MetricProperty); set => SetValue(MetricProperty, value); }

    private double MetricValue(HealthHeatCell cell) => Metric switch
    {
        HealthHeatMetric.Peak => cell.PeakLoadPercent,
        HealthHeatMetric.Commit => cell.AverageCommitPercent,
        _ => cell.AverageLoadPercent
    };
    public Brush CellBrush { get => (Brush)GetValue(CellBrushProperty); set => SetValue(CellBrushProperty, value); }
    public Brush EmptyBrush { get => (Brush)GetValue(EmptyBrushProperty); set => SetValue(EmptyBrushProperty, value); }
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public Brush HighlightBrush { get => (Brush)GetValue(HighlightBrushProperty); set => SetValue(HighlightBrushProperty, value); }
    public string TitleFormat { get => (string)GetValue(TitleFormatProperty); set => SetValue(TitleFormatProperty, value); }
    public string AverageLabel { get => (string)GetValue(AverageLabelProperty); set => SetValue(AverageLabelProperty, value); }
    public string PeakLabel { get => (string)GetValue(PeakLabelProperty); set => SetValue(PeakLabelProperty, value); }
    public string CommitLabel { get => (string)GetValue(CommitLabelProperty); set => SetValue(CommitLabelProperty, value); }
    public string TopAppLabel { get => (string)GetValue(TopAppLabelProperty); set => SetValue(TopAppLabelProperty, value); }
    public string NoDataLabel { get => (string)GetValue(NoDataLabelProperty); set => SetValue(NoDataLabelProperty, value); }

    /// <summary>Step 0–3 for an hour's average load: under 50%, 50–70%, 70–85%, 85% and up (tight).</summary>
    public static int Level(double load) => load switch
    {
        >= 85 => 3,
        >= 70 => 2,
        >= 50 => 1,
        _ => 0
    };

    private static double Cell(double width) => Math.Clamp((width - LabelWidth - Gap * 23) / 24, MinCell, MaxCell);

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        var width = double.IsInfinity(availableSize.Width) ? 520 : availableSize.Width;
        var cell = Cell(width);
        var rows = Math.Max(1, Days.Count);
        return new Size(Math.Min(width, LabelWidth + 24 * cell + 23 * Gap), rows * (cell + Gap) + AxisHeight);
    }

    private Rect CellRect(int dayIndex, int hour, double cell) =>
        new(LabelWidth + hour * (cell + Gap), dayIndex * (cell + Gap), cell, cell);

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var cell = Cell(ActualWidth);
        var hover = HoverIndex;
        for (var dayIndex = 0; dayIndex < Days.Count; dayIndex++)
        {
            var day = Days[dayIndex];
            var label = HealthChartText.Format(this, this, day.Date.ToString("MM-dd", CultureInfo.InvariantCulture), LabelBrush, 11);
            context.DrawText(label, new Point(0, dayIndex * (cell + Gap) + (cell - label.Height) / 2));
            for (var hour = 0; hour < Math.Min(24, day.FirstFutureHour); hour++)
            {
                var rect = CellRect(dayIndex, hour, cell);
                if (day.Cells[hour] is { } value)
                {
                    context.PushOpacity(LevelOpacity[Level(MetricValue(value))]);
                    context.DrawRoundedRectangle(CellBrush, null, rect, 3, 3);
                    context.Pop();
                }
                else
                {
                    context.DrawRoundedRectangle(EmptyBrush, null, rect, 3, 3);
                }
            }
        }
        // Hovered cell: a ring just outside it, so the colour itself stays readable.
        // A hover left over from the previous range may point past the new rows.
        if (hover >= 0 && hover / 24 < Days.Count && hover % 24 < Days[hover / 24].FirstFutureHour)
        {
            var rect = CellRect(hover / 24, hover % 24, cell);
            rect.Inflate(1.5, 1.5);
            context.DrawRoundedRectangle(null, new Pen(HighlightBrush, 1.5), rect, 4, 4);
        }
        var axisTop = Days.Count * (cell + Gap) + 2;
        foreach (var hour in new[] { 0, 6, 12, 18, 23 })
        {
            var text = HealthChartText.Format(this, this, hour.ToString("00", CultureInfo.InvariantCulture), LabelBrush, 11);
            context.DrawText(text, new Point(LabelWidth + hour * (cell + Gap) + (cell - text.Width) / 2, axisTop));
        }
    }

    protected override (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position)
    {
        var cell = Cell(ActualWidth);
        var hour = (int)Math.Floor((position.X - LabelWidth) / (cell + Gap));
        var dayIndex = (int)Math.Floor(position.Y / (cell + Gap));
        if (hour is < 0 or >= 24 || dayIndex < 0 || dayIndex >= Days.Count) return null;
        var day = Days[dayIndex];
        if (hour >= day.FirstFutureHour) return null;
        var rect = CellRect(dayIndex, hour, cell);
        var title = string.Format(CultureInfo.CurrentCulture, TitleFormat, day.Date.ToDateTime(TimeOnly.MinValue), hour, (hour + 1) % 24);
        var anchor = new Point(rect.Right, rect.Top + rect.Height / 2);
        if (day.Cells[hour] is not { } value)
            return (dayIndex * 24 + hour, title, new[] { new ChartTooltipRow(EmptyBrush, NoDataLabel, string.Empty) }, anchor);
        var level = LevelBrush(MetricValue(value));
        var rows = new List<ChartTooltipRow>
        {
            new(Metric == HealthHeatMetric.Average ? level : Brushes.Transparent, AverageLabel, $"{value.AverageLoadPercent:0}%", Metric == HealthHeatMetric.Average),
            new(Metric == HealthHeatMetric.Peak ? level : Brushes.Transparent, PeakLabel, $"{value.PeakLoadPercent:0}%", Metric == HealthHeatMetric.Peak),
            new(Metric == HealthHeatMetric.Commit ? level : Brushes.Transparent, CommitLabel, $"{value.AverageCommitPercent:0}%", Metric == HealthHeatMetric.Commit)
        };
        if (!string.IsNullOrEmpty(value.TopAppName))
            rows.Add(new ChartTooltipRow(Brushes.Transparent, TopAppLabel, $"{value.TopAppName} · {DisplayFormat.Bytes(value.TopAppPrivateBytes)}"));
        return (dayIndex * 24 + hour, title, rows, anchor);
    }

    private Brush LevelBrush(double load)
    {
        var brush = CellBrush.CloneCurrentValue();
        brush.Opacity = LevelOpacity[Level(load)];
        brush.Freeze();
        return brush;
    }
}

/// <summary>One bar of <see cref="HealthRankBars"/>; <paramref name="Details"/> fill the hover card.</summary>
public sealed record HealthRankItem(
    string Name,
    double Value,
    string ValueText,
    string SecondaryText,
    IReadOnlyList<(string Label, string Value)> Details);

/// <summary>
/// A ranked list as rounded horizontal bars (name · bar · value · secondary value), scaled to
/// the largest item. Bars grow in when the data changes; hovering a row highlights it and
/// shows its details in the shared chart card.
/// </summary>
public sealed class HealthRankBars : HoverChart
{
    public const double RowHeight = 40;
    private const double BarHeight = 8;
    private const double ValueWidth = 76;
    private const double SecondaryWidth = 170;

    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IReadOnlyList<HealthRankItem>), typeof(HealthRankBars),
        new FrameworkPropertyMetadata(Array.Empty<HealthRankItem>(), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnItemsChanged));
    public static readonly DependencyProperty BarBrushProperty = RegisterBrush<HealthRankBars>(nameof(BarBrush));
    public static readonly DependencyProperty TrackBrushProperty = RegisterBrush<HealthRankBars>(nameof(TrackBrush));
    public static readonly DependencyProperty TextBrushProperty = RegisterBrush<HealthRankBars>(nameof(TextBrush));
    public static readonly DependencyProperty MutedBrushProperty = RegisterBrush<HealthRankBars>(nameof(MutedBrush));
    public static readonly DependencyProperty CursorBrushProperty = RegisterBrush<HealthRankBars>(nameof(CursorBrush));
    public static readonly DependencyProperty SelectedBrushProperty = RegisterBrush<HealthRankBars>(nameof(SelectedBrush));
    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(HealthRankBars),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(HealthRankBars),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<HealthRankItem> Items { get => (IReadOnlyList<HealthRankItem>)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public Brush BarBrush { get => (Brush)GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedBrush { get => (Brush)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }
    public Brush CursorBrush { get => (Brush)GetValue(CursorBrushProperty); set => SetValue(CursorBrushProperty, value); }
    public Brush SelectedBrush { get => (Brush)GetValue(SelectedBrushProperty); set => SetValue(SelectedBrushProperty, value); }
    /// <summary>The row whose details are open below the list; -1 for none.</summary>
    public int SelectedIndex { get => (int)GetValue(SelectedIndexProperty); set => SetValue(SelectedIndexProperty, value); }

    /// <summary>Raised when a row is clicked, with the row index.</summary>
    public event EventHandler<int>? ItemActivated;

    /// <summary>Raised when the hovered row changes, with its index or -1.</summary>
    public event EventHandler<int>? HoveredItemChanged;

    protected override void OnHoverChanged()
    {
        base.OnHoverChanged();
        HoveredItemChanged?.Invoke(this, HoverIndex);
    }

    public HealthRankBars() => Cursor = System.Windows.Input.Cursors.Hand;

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var index = (int)Math.Floor(e.GetPosition(this).Y / RowHeight);
        if (index < 0 || index >= Items.Count) return;
        e.Handled = true;
        ItemActivated?.Invoke(this, index);
    }

    private static void OnItemsChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var bars = (HealthRankBars)owner;
        if (MotionPolicy.Current.IsEnabled && bars.IsLoaded && bars.IsVisible)
        {
            bars.BeginAnimation(ProgressProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(520))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            bars.BeginAnimation(ProgressProperty, null);
            bars.SetValue(ProgressProperty, 1d);
        }
        bars.RefreshHover();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        return new Size(width, Items.Count * RowHeight);
    }

    private (double NameWidth, double TrackLeft, double TrackWidth) Columns()
    {
        var nameWidth = Math.Clamp(ActualWidth * 0.2, 110, 190);
        var trackLeft = nameWidth + 12;
        var trackWidth = Math.Max(40, ActualWidth - trackLeft - 16 - ValueWidth - SecondaryWidth);
        return (nameWidth, trackLeft, trackWidth);
    }

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var items = Items;
        if (items.Count == 0 || ActualWidth <= 1) return;
        var (nameWidth, trackLeft, trackWidth) = Columns();
        var max = Math.Max(items.Max(item => item.Value), double.Epsilon);
        var progress = (double)GetValue(ProgressProperty);
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var top = index * RowHeight;
            if (index == SelectedIndex)
                context.DrawRoundedRectangle(SelectedBrush, null, new Rect(-8, top + 2, ActualWidth + 16, RowHeight - 4), 8, 8);
            else if (index == HoverIndex)
                context.DrawRoundedRectangle(CursorBrush, null, new Rect(-8, top + 2, ActualWidth + 16, RowHeight - 4), 8, 8);
            var middle = top + RowHeight / 2;

            var name = HealthChartText.Format(this, this, item.Name, TextBrush, 13, semiBold: true);
            name.MaxTextWidth = nameWidth;
            name.MaxLineCount = 1;
            name.Trimming = TextTrimming.CharacterEllipsis;
            context.DrawText(name, new Point(0, middle - name.Height / 2));

            var track = new Rect(trackLeft, middle - BarHeight / 2, trackWidth, BarHeight);
            context.DrawRoundedRectangle(TrackBrush, null, track, BarHeight / 2, BarHeight / 2);
            var fillWidth = Math.Max(BarHeight, trackWidth * item.Value / max * progress);
            context.DrawRoundedRectangle(BarBrush, null, new Rect(trackLeft, track.Top, fillWidth, BarHeight), BarHeight / 2, BarHeight / 2);

            var value = HealthChartText.Format(this, this, item.ValueText, TextBrush, 13, semiBold: true);
            context.DrawText(value, new Point(trackLeft + trackWidth + 16 + ValueWidth - value.Width, middle - value.Height / 2));
            var secondary = HealthChartText.Format(this, this, item.SecondaryText, MutedBrush, 12);
            secondary.MaxTextWidth = SecondaryWidth - 8;
            secondary.MaxLineCount = 1;
            secondary.Trimming = TextTrimming.CharacterEllipsis;
            context.DrawText(secondary, new Point(ActualWidth - Math.Min(secondary.Width, SecondaryWidth - 8), middle - secondary.Height / 2));
        }
    }

    protected override (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position)
    {
        var index = (int)Math.Floor(position.Y / RowHeight);
        if (index < 0 || index >= Items.Count || position.X < 0 || position.X > ActualWidth) return null;
        var item = Items[index];
        var (_, trackLeft, trackWidth) = Columns();
        var max = Math.Max(Items.Max(entry => entry.Value), double.Epsilon);
        var rows = item.Details
            .Select((detail, row) => new ChartTooltipRow(row == 0 ? BarBrush : Brushes.Transparent, detail.Label, detail.Value))
            .ToArray();
        // The card sits at the end of the hovered bar.
        var anchor = new Point(trackLeft + Math.Max(BarHeight, trackWidth * item.Value / max), index * RowHeight + RowHeight / 2);
        return (index, item.Name, rows, anchor);
    }
}

/// <summary>
/// A thin rounded gauge for a percentage, optionally with a threshold tick; the fill turns to
/// <see cref="WarningBrush"/> at or past the threshold. The value eases to its new position.
/// </summary>
public sealed class HealthMeter : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(HealthMeter),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender, OnValueChanged));
    public static readonly DependencyProperty ThresholdProperty = DependencyProperty.Register(
        nameof(Threshold), typeof(double), typeof(HealthMeter),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty CautionThresholdProperty = DependencyProperty.Register(
        nameof(CautionThreshold), typeof(double), typeof(HealthMeter),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty DangerBrushProperty = DependencyProperty.Register(
        nameof(DangerBrush), typeof(Brush), typeof(HealthMeter), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(HealthMeter), new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty WarningBrushProperty = DependencyProperty.Register(
        nameof(WarningBrush), typeof(Brush), typeof(HealthMeter), new FrameworkPropertyMetadata(Brushes.Orange, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(HealthMeter), new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TickBrushProperty = DependencyProperty.Register(
        nameof(TickBrush), typeof(Brush), typeof(HealthMeter), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DependencyProperty ShownProperty = DependencyProperty.Register(
        "Shown", typeof(double), typeof(HealthMeter), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Threshold { get => (double)GetValue(ThresholdProperty); set => SetValue(ThresholdProperty, value); }
    public Brush FillBrush { get => (Brush)GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }
    /// <summary>With a caution level the fill has three tiers: below it, up to <see cref="Threshold"/>, and at or past it.</summary>
    public double CautionThreshold { get => (double)GetValue(CautionThresholdProperty); set => SetValue(CautionThresholdProperty, value); }
    public Brush? DangerBrush { get => (Brush?)GetValue(DangerBrushProperty); set => SetValue(DangerBrushProperty, value); }

    /// <summary>0 normal, 1 caution, 2 at or past the threshold.</summary>
    public static int Tier(double value, double caution, double threshold) =>
        !double.IsNaN(threshold) && value >= threshold ? 2
        : !double.IsNaN(caution) && value >= caution ? 1
        : 0;
    public Brush WarningBrush { get => (Brush)GetValue(WarningBrushProperty); set => SetValue(WarningBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush TickBrush { get => (Brush)GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }

    public HealthMeter() => Height = 10;

    private static void OnValueChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var meter = (HealthMeter)owner;
        var target = Math.Clamp((double)e.NewValue, 0, 100);
        if (MotionPolicy.Current.IsEnabled && meter.IsLoaded && meter.IsVisible)
        {
            meter.BeginAnimation(ShownProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(480))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            }, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            meter.BeginAnimation(ShownProperty, null);
            meter.SetValue(ShownProperty, target);
        }
    }

    protected override void OnRender(DrawingContext context)
    {
        var width = ActualWidth;
        if (width <= 4) return;
        const double bar = 6;
        var top = (ActualHeight - bar) / 2;
        context.DrawRoundedRectangle(TrackBrush, null, new Rect(0, top, width, bar), bar / 2, bar / 2);
        var shown = (double)GetValue(ShownProperty);
        if (shown > 0)
        {
            var tier = Tier(Value, CautionThreshold, Threshold);
            // Two tiers (no caution level): past the threshold is a warning. Three tiers: caution is
            // the warning colour and past the threshold is danger.
            var fill = tier switch
            {
                2 when !double.IsNaN(CautionThreshold) && DangerBrush is not null => DangerBrush,
                2 => WarningBrush,
                1 => WarningBrush,
                _ => FillBrush
            };
            context.DrawRoundedRectangle(fill, null,
                new Rect(0, top, Math.Max(bar, width * shown / 100), bar), bar / 2, bar / 2);
        }
        if (!double.IsNaN(Threshold))
        {
            var x = Math.Round(width * Threshold / 100) + 0.5;
            context.DrawLine(new Pen(TickBrush, 1.5), new Point(x, 0), new Point(x, ActualHeight));
        }
    }
}

/// <summary>
/// One small bar per day (minutes at high load), scaled to at least an hour so a calm week stays
/// low; a day without high load still shows a short neutral stub.
/// </summary>
public sealed class HealthMiniBars : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(HealthMiniBars),
        new FrameworkPropertyMetadata(Array.Empty<double>(), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BarBrushProperty = DependencyProperty.Register(
        nameof(BarBrush), typeof(Brush), typeof(HealthMiniBars), new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty EmptyBrushProperty = DependencyProperty.Register(
        nameof(EmptyBrush), typeof(Brush), typeof(HealthMiniBars), new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double> Values { get => (IReadOnlyList<double>)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush BarBrush { get => (Brush)GetValue(BarBrushProperty); set => SetValue(BarBrushProperty, value); }
    public Brush EmptyBrush { get => (Brush)GetValue(EmptyBrushProperty); set => SetValue(EmptyBrushProperty, value); }

    /// <summary>The value that fills a bar when every value is smaller; an hour of high load by default.</summary>
    public double MinimumScale { get; set; } = 60;

    public HealthMiniBars() => Height = 22;

    protected override void OnRender(DrawingContext context)
    {
        var values = Values;
        if (values.Count == 0 || ActualWidth <= 4) return;
        const double gap = 3;
        var width = (ActualWidth - gap * (values.Count - 1)) / values.Count;
        // At least an hour of high load fills a daily bar; an hourly bar is full at 60 minutes.
        var scale = Math.Max(MinimumScale, values.Max());
        for (var index = 0; index < values.Count; index++)
        {
            var height = values[index] <= 0 ? 3 : Math.Max(3, ActualHeight * values[index] / scale);
            context.DrawRoundedRectangle(values[index] <= 0 ? EmptyBrush : BarBrush, null,
                new Rect(index * (width + gap), ActualHeight - height, width, height), 2, 2);
        }
    }
}

/// <summary>One coloured series of <see cref="HealthTrendChart"/>; null values are unrecorded hours (gaps).</summary>
public sealed record HealthChartSeries(string Name, Brush Brush, IReadOnlyList<double?> Values)
{
    /// <summary>The "other" series: listed last in the hover card whatever its size.</summary>
    public bool IsOther { get; init; }

    /// <summary>Per hour (aligned with <see cref="Values"/>), what the value is made of, listed under its row in the hover card.</summary>
    public IReadOnlyList<IReadOnlyList<(string Label, string Value)>?> Details { get; init; } = Array.Empty<IReadOnlyList<(string, string)>?>();
}

/// <summary>
/// Hourly bytes over the selected range as smooth lines. With no focus (FocusIndex -1) every
/// line is drawn alike on one scale that fits them all. With a focus, the focused line is drawn
/// solid over a soft fade, with a glowing marker at its peak and its change from the first to the
/// latest reading at the end; the others stay thin and faint for context.
/// No value axis: a dashed baseline, the first and last hour and the peak hour; values come from
/// the hover card, which follows a thin cursor line. Unrecorded hours break the lines.
/// </summary>
public sealed class HealthTrendChart : HoverChart
{
    private const double AxisHeight = 22;
    private const double TopPad = 34;
    private const double SidePad = 6;
    private const double EndPad = 50;

    public static readonly DependencyProperty HoursProperty = DependencyProperty.Register(
        nameof(Hours), typeof(IReadOnlyList<DateTimeOffset>), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(Array.Empty<DateTimeOffset>(), FrameworkPropertyMetadataOptions.AffectsRender, (owner, _) => ((HealthTrendChart)owner).RebuildSlots()));
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series), typeof(IReadOnlyList<HealthChartSeries>), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(Array.Empty<HealthChartSeries>(), FrameworkPropertyMetadataOptions.AffectsRender, OnSeriesChanged));
    public static readonly DependencyProperty FocusIndexProperty = DependencyProperty.Register(
        nameof(FocusIndex), typeof(int), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender, OnFocusChanged));
    /// <summary>A series to preview while every line is shown (a hovered legend entry); -1 for none.</summary>
    public static readonly DependencyProperty PreviewIndexProperty = DependencyProperty.Register(
        nameof(PreviewIndex), typeof(int), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(-1, (owner, _) => ((HealthTrendChart)owner).UpdatePreview()));
    public static readonly DependencyProperty BaselineBrushProperty = RegisterBrush<HealthTrendChart>(nameof(BaselineBrush));
    public static readonly DependencyProperty LabelBrushProperty = RegisterBrush<HealthTrendChart>(nameof(LabelBrush));
    public static readonly DependencyProperty CursorBrushProperty = RegisterBrush<HealthTrendChart>(nameof(CursorBrush));
    public static readonly DependencyProperty SurfaceBrushProperty = RegisterBrush<HealthTrendChart>(nameof(SurfaceBrush));
    public static readonly DependencyProperty UpBrushProperty = RegisterBrush<HealthTrendChart>(nameof(UpBrush));
    public static readonly DependencyProperty DownBrushProperty = RegisterBrush<HealthTrendChart>(nameof(DownBrush));
    /// <summary>Card title: {0} the hour start.</summary>
    public static readonly DependencyProperty TitleFormatProperty = RegisterText<HealthTrendChart>(nameof(TitleFormat));
    /// <summary>Peak marker label: {0} the value.</summary>
    public static readonly DependencyProperty PeakFormatProperty = RegisterText<HealthTrendChart>(nameof(PeakFormat));
    public static readonly DependencyProperty NoDataLabelProperty = RegisterText<HealthTrendChart>(nameof(NoDataLabel));

    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));
    private static readonly DashStyle BaselineDash = new(new[] { 3d, 4d }, 0);
    // Fractional hour index the cursor line and dots are drawn at; eases toward the hovered hour
    // so the cursor glides with the card instead of jumping from hour to hour.
    private static readonly DependencyProperty CursorPositionProperty = DependencyProperty.Register(
        "CursorPosition", typeof(double), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(-1d, FrameworkPropertyMetadataOptions.AffectsRender));
    private bool _cursorShown;
    // Preview while every line is shown: the series under the pointer or a hovered legend entry
    // gets its fill and a heavier line; PreviewLevel eases it in and out.
    private static readonly DependencyProperty PreviewLevelProperty = DependencyProperty.Register(
        "PreviewLevel", typeof(double), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    private int _pointerPreview = -1;
    private int _shownPreview = -1;
    // The line handed over when the preview moves straight to another one: it fades out while the
    // new one fades in, so the rest of the chart stays dimmed instead of flashing back (2026-11-27).
    private static readonly DependencyProperty OutgoingLevelProperty = DependencyProperty.Register(
        "OutgoingLevel", typeof(double), typeof(HealthTrendChart),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    private int _outgoingPreview = -1;
    // The scale and plot of the last frame, to find the line under the pointer.
    private double _lastMax = 1;
    // Hour indexes that have a reading in any series. The x axis runs over these only, so the
    // time MuseRAM was not running (PC off, app closed) is skipped instead of drawn as a gap.
    private int[] _slots = Array.Empty<int>();

    public IReadOnlyList<DateTimeOffset> Hours { get => (IReadOnlyList<DateTimeOffset>)GetValue(HoursProperty); set => SetValue(HoursProperty, value); }
    public IReadOnlyList<HealthChartSeries> Series { get => (IReadOnlyList<HealthChartSeries>)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    /// <summary>The highlighted series, the others drawn faint; -1 shows every line alike.</summary>
    public int FocusIndex { get => (int)GetValue(FocusIndexProperty); set => SetValue(FocusIndexProperty, value); }
    public int PreviewIndex { get => (int)GetValue(PreviewIndexProperty); set => SetValue(PreviewIndexProperty, value); }

    private static void OnFocusChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var chart = (HealthTrendChart)owner;
        chart._pointerPreview = -1;
        // The new view rises from the baseline, as the lines do when the chart is first shown.
        chart.Rise();
        chart.UpdatePreview();
        chart.RefreshHover();
    }

    /// <summary>The series previewed now: a hovered legend entry first, else the line under the pointer; only while every line is shown.</summary>
    private int EffectivePreview => Focus >= 0 ? -1 : PreviewIndex >= 0 && PreviewIndex < Series.Count ? PreviewIndex : _pointerPreview;

    private void UpdatePreview()
    {
        var target = EffectivePreview;
        if (target >= 0 && target == _shownPreview && (double)GetValue(PreviewLevelProperty) > 0.99) return;
        var animate = MotionPolicy.Current.IsEnabled && IsLoaded && IsVisible;
        if (target >= 0)
        {
            var level = (double)GetValue(PreviewLevelProperty);
            var from = level;
            if (target != _shownPreview && _shownPreview >= 0 && level > 0)
            {
                // Straight from one line to another: cross-fade.
                _outgoingPreview = _shownPreview;
                from = 0;
                if (animate)
                {
                    BeginAnimation(OutgoingLevelProperty, new DoubleAnimation(level, 0, TimeSpan.FromMilliseconds(180))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                }
            }
            if (target == _outgoingPreview)
            {
                // Back to the line that was fading out: take over its level instead of restarting.
                from = Math.Max(from, (double)GetValue(OutgoingLevelProperty));
                _outgoingPreview = -1;
                BeginAnimation(OutgoingLevelProperty, null);
                SetValue(OutgoingLevelProperty, 0d);
            }
            _shownPreview = target;
            if (!animate)
            {
                _outgoingPreview = -1;
                BeginAnimation(OutgoingLevelProperty, null);
                SetValue(OutgoingLevelProperty, 0d);
                BeginAnimation(PreviewLevelProperty, null);
                SetValue(PreviewLevelProperty, 1d);
                return;
            }
            BeginAnimation(PreviewLevelProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            return;
        }
        // Fade the last preview out, keeping its index until it is gone.
        if (!animate || _shownPreview < 0) { BeginAnimation(PreviewLevelProperty, null); SetValue(PreviewLevelProperty, 0d); return; }
        BeginAnimation(PreviewLevelProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }
    public Brush BaselineBrush { get => (Brush)GetValue(BaselineBrushProperty); set => SetValue(BaselineBrushProperty, value); }
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public Brush CursorBrush { get => (Brush)GetValue(CursorBrushProperty); set => SetValue(CursorBrushProperty, value); }
    public Brush SurfaceBrush { get => (Brush)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    /// <summary>Change label colour for growth (more memory is the bad direction).</summary>
    public Brush UpBrush { get => (Brush)GetValue(UpBrushProperty); set => SetValue(UpBrushProperty, value); }
    public Brush DownBrush { get => (Brush)GetValue(DownBrushProperty); set => SetValue(DownBrushProperty, value); }
    public string TitleFormat { get => (string)GetValue(TitleFormatProperty); set => SetValue(TitleFormatProperty, value); }
    public string PeakFormat { get => (string)GetValue(PeakFormatProperty); set => SetValue(PeakFormatProperty, value); }
    public string NoDataLabel { get => (string)GetValue(NoDataLabelProperty); set => SetValue(NoDataLabelProperty, value); }

    private static void OnSeriesChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var chart = (HealthTrendChart)owner;
        chart.RebuildSlots();
        // New data starts with no preview carried over.
        chart._pointerPreview = -1;
        chart._shownPreview = -1;
        chart._outgoingPreview = -1;
        chart.BeginAnimation(PreviewLevelProperty, null);
        chart.SetValue(PreviewLevelProperty, 0d);
        chart.BeginAnimation(OutgoingLevelProperty, null);
        chart.SetValue(OutgoingLevelProperty, 0d);
        chart.Rise();
        chart.RefreshHover();
    }

    /// <summary>Lines, fills and markers grow from the baseline (instant when motion is off).</summary>
    private void Rise()
    {
        if (MotionPolicy.Current.IsEnabled && IsLoaded && IsVisible)
        {
            BeginAnimation(ProgressProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(560))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            BeginAnimation(ProgressProperty, null);
            SetValue(ProgressProperty, 1d);
        }
    }

    protected override void OnHoverChanged()
    {
        var target = HoverIndex;
        if (target < 0)
        {
            _cursorShown = false;
            BeginAnimation(CursorPositionProperty, null);
            SetValue(CursorPositionProperty, -1d);
            return;
        }
        if (!_cursorShown || !MotionPolicy.Current.IsEnabled)
        {
            _cursorShown = true;
            BeginAnimation(CursorPositionProperty, null);
            SetValue(CursorPositionProperty, (double)target);
            return;
        }
        BeginAnimation(CursorPositionProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    /// <summary>A series' value at a fractional hour: interpolated between recorded neighbours, else the nearest recorded hour.</summary>
    private double? ValueAtPosition(int series, double position)
    {
        var lower = (int)Math.Floor(position);
        var upper = Math.Min(SlotCount - 1, lower + 1);
        var a = lower >= 0 ? ValueAt(series, lower) : null;
        var b = ValueAt(series, upper);
        if (a is { } left && b is { } right) return left + (right - left) * (position - lower);
        var nearest = (int)Math.Round(position);
        return nearest >= 0 && nearest < SlotCount ? ValueAt(series, nearest) : null;
    }

    /// <summary>First and latest recorded values of a series, and their change in percent (null when undefined).</summary>
    public static (double? First, double? Last, double? ChangePercent) Change(IReadOnlyList<double?> values)
    {
        var first = values.FirstOrDefault(value => value.HasValue);
        var last = values.LastOrDefault(value => value.HasValue);
        double? change = first is > 0 && last is { } end ? (end - first.Value) / first.Value * 100 : null;
        return (first, last, change);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        return new Size(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 200 : availableSize.Height);
    }

    private Rect Plot => new(SidePad, TopPad, Math.Max(10, ActualWidth - SidePad - EndPad), Math.Max(10, ActualHeight - TopPad - AxisHeight));

    private void RebuildSlots() => _slots = Enumerable.Range(0, Hours.Count)
        .Where(hour => Series.Any(series => hour < series.Values.Count && series.Values[hour].HasValue))
        .ToArray();

    /// <summary>Recorded hours shown on the axis.</summary>
    private int SlotCount => _slots.Length;

    private DateTimeOffset SlotHour(int slot) => Hours[_slots[slot]];

    /// <summary>
    /// Slots where recording resumed after a pause: the hour before it has no reading. These get a
    /// faint separator, so the joined line does not hide that time was skipped there.
    /// </summary>
    public static IReadOnlyList<int> Resumptions(IReadOnlyList<int> slots)
    {
        var result = new List<int>();
        for (var slot = 1; slot < slots.Count; slot++)
        {
            if (slots[slot] - slots[slot - 1] > 1) result.Add(slot);
        }
        return result;
    }

    private double X(int slot, Rect plot) => SlotCount <= 1
        ? plot.Left + plot.Width / 2
        : plot.Left + plot.Width * slot / (SlotCount - 1);

    private int Focus => Series.Count == 0 || FocusIndex < 0 ? -1 : Math.Min(FocusIndex, Series.Count - 1);

    private double? ValueAt(int series, int slot)
    {
        var hour = _slots[slot];
        return hour < Series[series].Values.Count ? Series[series].Values[hour] : null;
    }

    // Day and hour once the range spans more than one day.
    private string HourText(DateTimeOffset hour) =>
        hour.ToString(Hours.Count > 0 && (Hours[^1] - Hours[0]).TotalHours > 30 ? "MM-dd HH:00" : "HH:00", CultureInfo.InvariantCulture);

    // Scrolling the Health page made WPF's render thread re-tessellate this chart's ~45 lines,
    // fills, dashes and dots on every frame: 2.6-3.8 ms a frame on top of a fixed ~3.5 ms
    // present, past the 5.6 ms budget at 180 Hz, so the page ran at 90 fps (ETW, 2026-12-08).
    // Once nothing is animating, those shapes are drawn once into a device-pixel bitmap and the
    // chart draws that image; the cursor and the text stay vector so they keep ClearType and
    // move freely. While the chart rises, cross-fades or the theme fades, it draws as before.
    private RenderTargetBitmap? _shapes;
    private (Size Size, double ScaleX, double ScaleY, int Focus, int Preview, int Outgoing) _shapesKey;
    // Theme brushes change colour in place (with a fade) and do not re-run OnRender; the bitmap
    // has to watch them and wait for the fade to finish before drawing itself again.
    private Freezable[] _watchedBrushes = Array.Empty<Freezable>();
    private long _brushesChangedAt = long.MinValue / 2;
    private const long BrushSettleMilliseconds = 350;
    private System.Windows.Threading.DispatcherTimer? _brushSettleTimer;

    public HealthTrendChart()
    {
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) ReleaseShapes();
        };
    }

    private void ReleaseShapes()
    {
        _shapes = null;
        foreach (var brush in _watchedBrushes) brush.Changed -= OnWatchedBrushChanged;
        _watchedBrushes = Array.Empty<Freezable>();
    }

    private void OnWatchedBrushChanged(object? sender, EventArgs e)
    {
        _shapes = null;
        _brushesChangedAt = Environment.TickCount64;
        InvalidateVisual();
        _brushSettleTimer ??= new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(BrushSettleMilliseconds), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => { _brushSettleTimer!.Stop(); InvalidateVisual(); }, Dispatcher);
        _brushSettleTimer.Stop();
        _brushSettleTimer.Start();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // The cursor is drawn over the bitmap; everything else that affects rendering redraws it.
        if (_shapes is not null && e.Property != CursorPositionProperty &&
            e.Property.GetMetadata(this) is FrameworkPropertyMetadata { AffectsRender: true })
            _shapes = null;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    /// <summary>True when no rise, preview fade or theme fade is in progress.</summary>
    private bool IsSettled() =>
        (double)GetValue(ProgressProperty) >= 1 &&
        (double)GetValue(OutgoingLevelProperty) == 0 &&
        (double)GetValue(PreviewLevelProperty) is var level && (level == 0 || level == 1) &&
        Environment.TickCount64 - _brushesChangedAt >= BrushSettleMilliseconds;

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (SlotCount == 0 || Series.Count == 0 || ActualWidth <= 80) return;
        var plot = Plot;
        var focus = Focus;
        // With a focus the scale follows the focused series so it fills the chart, as the one line
        // a reader is looking at; larger context lines leave through the top (the card gives
        // their values). Without one the scale fits every line.
        var max = ScaleFor(focus);
        _lastMax = max;
        var progress = (double)GetValue(ProgressProperty);
        double Y(double value) => plot.Bottom - plot.Height * value / max * progress;
        var resumptions = Resumptions(_slots);

        // Each line's look, plus the preview while every line is shown.
        var preview = _shownPreview >= 0 && _shownPreview < Series.Count ? _shownPreview : -1;
        var previewLevel = focus < 0 && preview >= 0 ? (double)GetValue(PreviewLevelProperty) : 0;
        var outgoing = _outgoingPreview >= 0 && _outgoingPreview < Series.Count && _outgoingPreview != preview ? _outgoingPreview : -1;
        var outgoingLevel = focus < 0 && outgoing >= 0 ? (double)GetValue(OutgoingLevelProperty) : 0;
        var markers = Math.Clamp((progress - 0.6) / 0.4, 0, 1);
        var (peakIndex, peak, lastIndex, last, change) = focus >= 0 ? FocusMarkers(focus) : (-1, 0d, -1, null, null);

        void Shapes(DrawingContext target) => DrawShapes(target, plot, focus, max, Y, resumptions, preview, previewLevel, outgoing, outgoingLevel, markers, peakIndex, peak, lastIndex, last);
        if (IsSettled()) DrawShapesCached(context, Shapes, focus, preview, outgoing);
        else Shapes(context);

        var cursor = (double)GetValue(CursorPositionProperty);
        double CursorX() => SlotCount <= 1 ? plot.Left + plot.Width / 2 : plot.Left + plot.Width * cursor / (SlotCount - 1);
        var cursorVisible = HoverIndex >= 0 && cursor >= 0 && cursor <= SlotCount - 1;
        if (cursorVisible)
        {
            var x = CursorX();
            context.DrawLine(new Pen(CursorBrush, 1), new Point(x, plot.Top - 6), new Point(x, plot.Bottom));
        }

        if (focus < 0)
        {
            if (cursorVisible) DrawCursorDots(context, plot, Y, CursorX(), cursor, preview >= 0 && previewLevel > 0.5 ? preview : -1);
            DrawHourLabels(context, plot, resumptions, -1, null);
            return;
        }
        var focusBrush = Series[focus].Brush;
        var peakLabel = Rect.Empty;
        // Peak and change labels appear as the lines finish rising.
        context.PushOpacity(markers);
        if (peakIndex >= 0 && peakIndex != lastIndex)
        {
            var point = new Point(X(peakIndex, plot), Y(peak));
            var label = HealthChartText.Format(this, this, string.Format(CultureInfo.CurrentCulture, PeakFormat, DisplayFormat.Bytes((long)peak)), focusBrush, 12, semiBold: true);
            var labelX = Math.Clamp(point.X - label.Width / 2, plot.Left, plot.Right + EndPad - SidePad - label.Width);
            var labelY = Math.Max(0, point.Y - 16 - label.Height);
            context.DrawText(label, new Point(labelX, labelY));
            peakLabel = new Rect(labelX, labelY, label.Width, label.Height);
        }
        if (lastIndex >= 0 && last is { } lastValue && change is { } percent && Math.Abs(percent) >= 1)
        {
            // The change since the first reading in the range, above the latest reading's dot.
            var point = new Point(X(lastIndex, plot), Y(lastValue));
            var brush = percent >= 5 ? UpBrush : percent <= -5 ? DownBrush : LabelBrush;
            var text = HealthChartText.Format(this, this, (percent > 0 ? "+" : string.Empty) + percent.ToString("0", CultureInfo.InvariantCulture) + "%", brush, 12, semiBold: true);
            var textX = Math.Clamp(point.X - text.Width / 2, plot.Left, ActualWidth - text.Width);
            var textY = Math.Max(0, point.Y - 10 - text.Height);
            // When the peak is next to the end, the two labels would collide: go below the dot.
            if (peakLabel.IntersectsWith(new Rect(textX - 4, textY, text.Width + 8, text.Height)))
                textY = Math.Min(plot.Bottom - text.Height, point.Y + 8);
            context.DrawText(text, new Point(textX, textY));
        }
        context.Pop();

        if (cursorVisible) DrawCursorDots(context, plot, Y, CursorX(), cursor, focus);
        DrawHourLabels(context, plot, resumptions, peakIndex != lastIndex ? peakIndex : -1, markers > 0.5 ? focusBrush : null);
    }

    /// <summary>The focused line's peak and latest reading, and its change over the range.</summary>
    private (int PeakIndex, double Peak, int LastIndex, double? Last, double? Change) FocusMarkers(int focus)
    {
        var peakIndex = -1;
        double peak = double.MinValue;
        for (var hour = 0; hour < SlotCount; hour++)
        {
            if (ValueAt(focus, hour) is { } value && value > peak)
            {
                peak = value;
                peakIndex = hour;
            }
        }
        var (_, last, change) = Change(Series[focus].Values);
        var lastIndex = -1;
        for (var hour = SlotCount - 1; hour >= 0; hour--)
        {
            if (ValueAt(focus, hour).HasValue) { lastIndex = hour; break; }
        }
        return (peakIndex, peak, lastIndex, last, change);
    }

    private void DrawShapesCached(DrawingContext context, Action<DrawingContext> shapes, int focus, int preview, int outgoing)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var key = (RenderSize, dpi.DpiScaleX, dpi.DpiScaleY, focus, preview, outgoing);
        if (_shapes is null || _shapesKey != key)
        {
            var width = (int)Math.Ceiling(RenderSize.Width * dpi.DpiScaleX);
            var height = (int)Math.Ceiling(RenderSize.Height * dpi.DpiScaleY);
            if (width <= 0 || height <= 0 || (long)width * height > 16_000_000)
            {
                shapes(context);
                return;
            }
            var visual = new DrawingVisual();
            using (var inner = visual.RenderOpen()) shapes(inner);
            var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            WatchBrushes();
            _shapes = bitmap;
            _shapesKey = key;
        }
        // One bitmap pixel per device pixel; layout rounding keeps the chart on whole pixels.
        context.DrawImage(_shapes, new Rect(0, 0, _shapes.PixelWidth / dpi.DpiScaleX, _shapes.PixelHeight / dpi.DpiScaleY));
    }

    private void WatchBrushes()
    {
        var brushes = new[] { BaselineBrush, SurfaceBrush }.Concat(Series.Select(series => series.Brush))
            .OfType<Freezable>().Where(brush => !brush.IsFrozen).Distinct().ToArray();
        if (brushes.SequenceEqual(_watchedBrushes)) return;
        foreach (var brush in _watchedBrushes) brush.Changed -= OnWatchedBrushChanged;
        foreach (var brush in brushes) brush.Changed += OnWatchedBrushChanged;
        _watchedBrushes = brushes;
    }

    /// <summary>Everything except the cursor and text: baseline, dividers, lines, fills and marker dots.</summary>
    private void DrawShapes(DrawingContext context, Rect plot, int focus, double max, Func<double, double> Y,
        IReadOnlyList<int> resumptions, int preview, double previewLevel, int outgoing, double outgoingLevel,
        double markers, int peakIndex, double peak, int lastIndex, double? last)
    {
        context.DrawLine(new Pen(BaselineBrush, 1) { DashStyle = BaselineDash },
            new Point(plot.Left, Math.Round(plot.Bottom) + 0.5), new Point(plot.Right + EndPad - SidePad, Math.Round(plot.Bottom) + 0.5));

        // Where recording resumed after a pause: a faint dotted divider between the two slots.
        var dividerPen = new Pen(BaselineBrush, 1) { DashStyle = BaselineDash };
        foreach (var slot in resumptions)
        {
            var x = Math.Round((X(slot - 1, plot) + X(slot, plot)) / 2) + 0.5;
            context.DrawLine(dividerPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
        }

        // During a cross-fade the two levels add up to about one, so the other lines stay dimmed.
        var dimLevel = Math.Min(1, previewLevel + outgoingLevel);
        var looks = new (double Opacity, double Thickness, double Fill)[Series.Count];
        for (var series = 0; series < Series.Count; series++)
        {
            var look = Look(series, focus);
            if (dimLevel > 0)
            {
                var emphasis = (series == preview ? previewLevel : 0) + (series == outgoing ? outgoingLevel : 0);
                look.Thickness += 0.6 * emphasis;
                look.Fill = Math.Max(look.Fill, 0.85 * emphasis);
                look.Opacity *= 1 - 0.45 * dimLevel * (1 - Math.Min(1, emphasis));
            }
            looks[series] = look;
        }

        // Stronger fills go last, on top; among equal ones the larger series sit behind, so a small
        // series is not buried under a large fill. Lines that leave the scale fade out over the top
        // edge instead of ending in a hard cut.
        var edge = new LinearGradientBrush(Colors.Transparent, Colors.Black, new Point(0, plot.Top), new Point(0, plot.Top + 28))
        {
            MappingMode = BrushMappingMode.Absolute
        };
        edge.Freeze();
        var top = new RectangleGeometry(new Rect(plot.Left - 4, plot.Top, plot.Width + 8, plot.Height + 2));
        top.Freeze();
        foreach (var series in Enumerable.Range(0, Series.Count).OrderBy(index => looks[index].Fill).ThenByDescending(SeriesMax))
        {
            var look = looks[series];
            if (look.Opacity <= 0.01) continue;
            var leaves = SeriesMax(series) > max * 0.95;
            if (leaves)
            {
                context.PushClip(top);
                context.PushOpacityMask(edge);
            }
            context.PushOpacity(look.Opacity);
            foreach (var run in Runs(series)) DrawLine(context, Points(series, run, plot, Y), Series[series].Brush, look.Thickness, look.Fill, plot);
            context.Pop();
            if (leaves)
            {
                context.Pop();
                context.Pop();
            }
        }

        if (focus < 0) return;
        var focusBrush = Series[focus].Brush;
        context.PushOpacity(markers);
        // Peak marker with a soft glow (its value is drawn as text over the bitmap).
        if (peakIndex >= 0 && peakIndex != lastIndex)
        {
            var point = new Point(X(peakIndex, plot), Y(peak));
            var glow = focusBrush.CloneCurrentValue();
            glow.Opacity = 0.22;
            glow.Freeze();
            context.DrawEllipse(glow, null, point, 9, 9);
            context.DrawEllipse(focusBrush, new Pen(SurfaceBrush, 2), point, 4.5, 4.5);
        }
        // Latest reading: a dot.
        if (lastIndex >= 0 && last is { } lastValue)
            context.DrawEllipse(focusBrush, new Pen(SurfaceBrush, 1.5), new Point(X(lastIndex, plot), Y(lastValue)), 3.5, 3.5);
        context.Pop();
    }

    /// <summary>Fill strength of every line while all are shown: a soft fade, lighter than a focused line's.</summary>
    private const double AllLinesFill = 0.4;

    /// <summary>A line's look when <paramref name="target"/> is in focus (-1: every line alike).</summary>
    private static (double Opacity, double Thickness, double Fill) Look(int series, int target) =>
        target < 0 ? (1, 1.8, AllLinesFill) : series == target ? (1, 2.2, 1) : (0.38, 1.5, 0);

    private double SeriesMax(int series) =>
        Series[series].Values.Where(value => value.HasValue).Select(value => value!.Value).DefaultIfEmpty(0).Max();

    /// <summary>The top of the scale with <paramref name="target"/> in focus: its own peak, or every line's.</summary>
    private double ScaleFor(int target) =>
        Math.Max(1, (target >= 0 ? SeriesMax(target) : Enumerable.Range(0, Series.Count).Select(SeriesMax).DefaultIfEmpty(0).Max()) * 1.12);

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_pointerPreview < 0) return;
        _pointerPreview = -1;
        UpdatePreview();
    }

    /// <summary>While every line is shown, previews the line within reach of the pointer at this hour.</summary>
    private void UpdatePointerPreview(int slot, Point position)
    {
        var nearest = -1;
        if (Focus < 0)
        {
            var plot = Plot;
            var progress = (double)GetValue(ProgressProperty);
            var best = 14d;
            for (var series = 0; series < Series.Count; series++)
            {
                if (ValueAt(series, slot) is not { } value) continue;
                var distance = Math.Abs(plot.Bottom - plot.Height * value / _lastMax * progress - position.Y);
                if (distance < best) { best = distance; nearest = series; }
            }
        }
        if (nearest == _pointerPreview) return;
        _pointerPreview = nearest;
        UpdatePreview();
    }

    /// <summary>Hover dots on every line at the cursor (not on lines above the plot).</summary>
    private void DrawCursorDots(DrawingContext context, Rect plot, Func<double, double> y, double x, double cursor, int focus)
    {
        for (var series = 0; series < Series.Count; series++)
        {
            if (ValueAtPosition(series, cursor) is not { } value || y(value) < plot.Top) continue;
            var radius = series == focus ? 4.5 : 3.5;
            context.DrawEllipse(Series[series].Brush, new Pen(SurfaceBrush, 2), new Point(x, y(value)), radius, radius);
        }
    }

    /// <summary>
    /// Hour labels: first and last, the peak hour in the focused line's colour, then the times
    /// recording resumed, each only where it does not collide with one already placed.
    /// </summary>
    private void DrawHourLabels(DrawingContext context, Rect plot, IReadOnlyList<int> resumptions, int peakIndex, Brush? peakBrush)
    {
        var taken = new List<(double From, double To)>();
        void Label(string text, Brush brush, bool semiBold, double centre, double? left = null)
        {
            var formatted = HealthChartText.Format(this, this, text, brush, 11, semiBold);
            var x = left ?? Math.Clamp(centre - formatted.Width / 2, plot.Left, ActualWidth - formatted.Width);
            if (taken.Any(span => x < span.To + 8 && x + formatted.Width > span.From - 8)) return;
            taken.Add((x, x + formatted.Width));
            context.DrawText(formatted, new Point(x, plot.Bottom + 5));
        }
        Label(HourText(SlotHour(0)), LabelBrush, false, 0, plot.Left);
        var endText = HealthChartText.Format(this, this, HourText(SlotHour(SlotCount - 1)), LabelBrush, 11);
        Label(HourText(SlotHour(SlotCount - 1)), LabelBrush, false, 0, ActualWidth - endText.Width);
        if (peakIndex >= 0 && peakBrush is not null)
            Label(HourText(SlotHour(peakIndex)), peakBrush, true, X(peakIndex, plot));
        foreach (var slot in resumptions)
            Label(HourText(SlotHour(slot)), LabelBrush, false, (X(slot - 1, plot) + X(slot, plot)) / 2);
    }

    private void DrawLine(DrawingContext context, Point[] points, Brush brush, double thickness, double fill, Rect plot)
    {
        if (points.Length == 0) return;
        if (points.Length == 1)
        {
            context.DrawEllipse(brush, null, points[0], thickness + 0.8, thickness + 0.8);
            return;
        }
        if (fill > 0.01)
        {
            // fill (0..1) scales the fade, so it can ease in and out.
            var color = brush is SolidColorBrush solid ? solid.Color : Colors.SteelBlue;
            var (top, bottom) = FadeAlpha(color, SurfaceBrush is SolidColorBrush surface ? surface.Color : Colors.Black);
            var fade = new LinearGradientBrush(
                Color.FromArgb((byte)Math.Round(top * Math.Min(1, fill)), color.R, color.G, color.B),
                Color.FromArgb((byte)Math.Round(bottom * Math.Min(1, fill)), color.R, color.G, color.B),
                90);
            fade.Freeze();
            var area = new StreamGeometry();
            using (var stream = area.Open())
            {
                stream.BeginFigure(new Point(points[0].X, plot.Bottom), true, true);
                stream.LineTo(points[0], false, false);
                HealthSparkline.AddMonotoneCurve(stream, points);
                stream.LineTo(new Point(points[^1].X, plot.Bottom), false, false);
            }
            area.Freeze();
            context.DrawGeometry(fade, null, area);
        }
        var line = new StreamGeometry();
        using (var stream = line.Open())
        {
            stream.BeginFigure(points[0], false, false);
            HealthSparkline.AddMonotoneCurve(stream, points);
        }
        line.Freeze();
        context.DrawGeometry(null, new Pen(brush, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, line);
    }

    /// <summary>
    /// Opacity of the fade under the focused line. On dark surfaces one strength suits every hue;
    /// on light ones pale hues (orange, aqua, yellow, pink) vanish at the strength that suits blue,
    /// so lighter colours get a stronger fade and the bottom keeps a trace of colour.
    /// </summary>
    public static (byte Top, byte Bottom) FadeAlpha(Color line, Color surface)
    {
        static double Luminance(Color color) => (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255;
        if (Luminance(surface) < 0.5) return (72, 0);
        var top = Math.Clamp(0.2 + Luminance(line) * 0.5, 0.3, 0.55);
        return ((byte)Math.Round(top * 255), 12);
    }

    /// <summary>Consecutive recorded hours of one series; each run is its own line so gaps stay gaps.</summary>
    private IEnumerable<(int From, int To)> Runs(int series)
    {
        var start = -1;
        for (var hour = 0; hour <= SlotCount; hour++)
        {
            var present = hour < SlotCount && ValueAt(series, hour).HasValue;
            if (present && start < 0) start = hour;
            if (!present && start >= 0)
            {
                yield return (start, hour - 1);
                start = -1;
            }
        }
    }

    private Point[] Points(int series, (int From, int To) run, Rect plot, Func<double, double> y)
    {
        var points = new Point[run.To - run.From + 1];
        for (var hour = run.From; hour <= run.To; hour++) points[hour - run.From] = new Point(X(hour, plot), y(ValueAt(series, hour)!.Value));
        return points;
    }

    protected override (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position)
    {
        if (SlotCount == 0 || Series.Count == 0) return null;
        var plot = Plot;
        if (position.X < plot.Left - 6 || position.X > plot.Right + 6) return null;
        var index = SlotCount <= 1 ? 0 : (int)Math.Round((position.X - plot.Left) / plot.Width * (SlotCount - 1));
        index = Math.Clamp(index, 0, SlotCount - 1);
        var title = string.Format(CultureInfo.CurrentCulture, TitleFormat, SlotHour(index).LocalDateTime);
        var focus = Focus;
        // While every line is shown, the line under the pointer is previewed and emphasised.
        UpdatePointerPreview(index, position);
        var emphasised = focus >= 0 ? focus : EffectivePreview;
        // Largest first; the focused line is emphasised, and what a value is made of follows its row.
        var hour = _slots[index];
        var rows = new List<ChartTooltipRow>();
        foreach (var series in Enumerable.Range(0, Series.Count)
                     .Where(series => ValueAt(series, index).HasValue)
                     .OrderBy(series => Series[series].IsOther)
                     .ThenByDescending(series => ValueAt(series, index)))
        {
            rows.Add(new ChartTooltipRow(Series[series].Brush, Series[series].Name, DisplayFormat.Bytes((long)ValueAt(series, index)!.Value), series == emphasised));
            if (hour < Series[series].Details.Count && Series[series].Details[hour] is { } details)
                rows.AddRange(details.Select(detail => new ChartTooltipRow(Brushes.Transparent, detail.Label, detail.Value) { Nested = true }));
        }
        if (rows.Count == 0) rows.Add(new ChartTooltipRow(Brushes.Transparent, NoDataLabel, string.Empty));
        return (index, title, rows, new Point(X(index, plot), position.Y));
    }
}

/// <summary>One part of <see cref="HealthCompositionBar"/>; the key keeps a part's width animating smoothly across updates.</summary>
public sealed record HealthCompositionPart(string Key, string Name, long Bytes, Brush Brush, string Description)
{
    /// <summary>Extra label/value rows for the hover card (a process's two sizes, what "other" holds).</summary>
    public IReadOnlyList<(string Label, string Value)> Details { get; init; } = Array.Empty<(string, string)>();
}

/// <summary>
/// Physical memory as one rounded bar split into parts (processes, kernel, compression, shared,
/// modified, standby, free), with a thin gap between parts. Widths glide to new values on each
/// update; hovering a part dims the others and shows its size, share and meaning.
/// </summary>
public sealed class HealthCompositionBar : HoverChart
{
    private const double BarHeight = 16;
    private const double Gap = 2;

    public static readonly DependencyProperty PartsProperty = DependencyProperty.Register(
        nameof(Parts), typeof(IReadOnlyList<HealthCompositionPart>), typeof(HealthCompositionBar),
        new FrameworkPropertyMetadata(Array.Empty<HealthCompositionPart>(), FrameworkPropertyMetadataOptions.AffectsRender, OnPartsChanged));
    public static readonly DependencyProperty SizeLabelProperty = RegisterText<HealthCompositionBar>(nameof(SizeLabel));
    public static readonly DependencyProperty ShareLabelProperty = RegisterText<HealthCompositionBar>(nameof(ShareLabel));

    private static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        "Progress", typeof(double), typeof(HealthCompositionBar),
        new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsRender));

    // Shares (of the total) the animation starts from, by part key.
    private Dictionary<string, double> _from = new();

    // A 16 px bar cannot hold the card beside a segment without covering the others.
    protected override bool TooltipBelow => true;

    public IReadOnlyList<HealthCompositionPart> Parts { get => (IReadOnlyList<HealthCompositionPart>)GetValue(PartsProperty); set => SetValue(PartsProperty, value); }
    public string SizeLabel { get => (string)GetValue(SizeLabelProperty); set => SetValue(SizeLabelProperty, value); }
    public string ShareLabel { get => (string)GetValue(ShareLabelProperty); set => SetValue(ShareLabelProperty, value); }

    private static void OnPartsChanged(DependencyObject owner, DependencyPropertyChangedEventArgs e)
    {
        var bar = (HealthCompositionBar)owner;
        var previous = (IReadOnlyList<HealthCompositionPart>?)e.OldValue ?? Array.Empty<HealthCompositionPart>();
        // Start from what is on screen now, mid-animation included.
        bar._from = bar.ShownShares(previous);
        if (MotionPolicy.Current.IsEnabled && bar.IsLoaded && bar.IsVisible && previous.Count > 0)
        {
            bar.BeginAnimation(ProgressProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            bar.BeginAnimation(ProgressProperty, null);
            bar.SetValue(ProgressProperty, 1d);
        }
        bar.RefreshHover();
    }

    public static Dictionary<string, double> Shares(IReadOnlyList<HealthCompositionPart> parts)
    {
        var total = Math.Max(1d, parts.Sum(part => (double)Math.Max(0, part.Bytes)));
        var shares = new Dictionary<string, double>();
        foreach (var part in parts) shares[part.Key] = Math.Max(0, part.Bytes) / total;
        return shares;
    }

    private Dictionary<string, double> ShownShares(IReadOnlyList<HealthCompositionPart> parts)
    {
        var target = Shares(parts);
        var progress = (double)GetValue(ProgressProperty);
        var result = new Dictionary<string, double>();
        foreach (var key in target.Keys.Union(_from.Keys))
        {
            var from = _from.TryGetValue(key, out var start) ? start : target.GetValueOrDefault(key);
            result[key] = from + (target.GetValueOrDefault(key) - from) * progress;
        }
        return result;
    }

    /// <summary>Shown share of each current part, interpolated from the previous update and normalised.</summary>
    private double[] Displayed()
    {
        var target = Shares(Parts);
        var progress = (double)GetValue(ProgressProperty);
        var shares = Parts.Select(part =>
        {
            var to = target[part.Key];
            var from = _from.TryGetValue(part.Key, out var start) ? start : to;
            return Math.Max(0, from + (to - from) * progress);
        }).ToArray();
        var sum = shares.Sum();
        return sum <= 0 ? shares : shares.Select(share => share / sum).ToArray();
    }

    private Rect[] Segments()
    {
        var shares = Displayed();
        var rects = new Rect[shares.Length];
        var shown = shares.Count(share => share * ActualWidth > 0.5);
        var usable = Math.Max(0, ActualWidth - Gap * Math.Max(0, shown - 1));
        var x = 0d;
        var top = (ActualHeight - BarHeight) / 2;
        for (var index = 0; index < shares.Length; index++)
        {
            var width = usable * shares[index];
            rects[index] = new Rect(x, top, width, BarHeight);
            if (share(index) * ActualWidth > 0.5) x += width + Gap;
        }
        return rects;

        double share(int index) => shares[index];
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        base.MeasureOverride(availableSize);
        return new Size(double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width, BarHeight + 8);
    }

    protected override void OnRender(DrawingContext context)
    {
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Parts.Count == 0 || ActualWidth <= 4) return;
        var rects = Segments();
        // One rounded outline for the whole bar; inner edges stay square, separated by gaps.
        context.PushClip(new RectangleGeometry(new Rect(0, rects[0].Top, ActualWidth, BarHeight), BarHeight / 2, BarHeight / 2));
        for (var index = 0; index < rects.Length; index++)
        {
            if (rects[index].Width <= 0.5) continue;
            context.PushOpacity(HoverIndex >= 0 && HoverIndex != index ? 0.4 : 1);
            context.DrawRectangle(Parts[index].Brush, null, rects[index]);
            context.Pop();
        }
        context.Pop();
    }

    protected override (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position)
    {
        if (Parts.Count == 0) return null;
        var rects = Segments();
        var total = Math.Max(1d, Parts.Sum(entry => (double)Math.Max(0, entry.Bytes)));
        for (var index = 0; index < rects.Length; index++)
        {
            var rect = rects[index];
            if (rect.Width <= 0.5 || position.X < rect.Left - Gap / 2 || position.X > rect.Right + Gap / 2) continue;
            var part = Parts[index];
            var rows = new List<ChartTooltipRow>
            {
                new(part.Brush, SizeLabel, DisplayFormat.Bytes(part.Bytes)),
                new(Brushes.Transparent, ShareLabel, (part.Bytes / total * 100).ToString("0.#", CultureInfo.CurrentCulture) + "%")
            };
            rows.AddRange(part.Details.Select(detail => new ChartTooltipRow(Brushes.Transparent, detail.Label, detail.Value)));
            if (!string.IsNullOrEmpty(part.Description)) rows.Add(new ChartTooltipRow(Brushes.Transparent, part.Description, string.Empty));
            return (index, part.Name, rows, new Point(rect.Left + rect.Width / 2, rect.Bottom));
        }
        return null;
    }
}

/// <summary>
/// A single-series trend: a smooth 1.5px curve (monotone, so it never overshoots the data)
/// over a soft fade of the same hue, with a small dot on the latest value. No axes; the row's
/// text carries the numbers.
/// </summary>
public sealed class HealthSparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IReadOnlyList<double>), typeof(HealthSparkline),
        new FrameworkPropertyMetadata(Array.Empty<double>(), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(HealthSparkline),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double> Values { get => (IReadOnlyList<double>)GetValue(ValuesProperty); set => SetValue(ValuesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext context)
    {
        if (Values is null || Values.Count < 2 || ActualWidth <= 12 || ActualHeight <= 10) return;
        // About one point per 6px: denser data only draws stair-steps, so it is averaged first.
        var values = Downsample(Values, Math.Max(8, (int)(ActualWidth / 6)));
        const double padX = 4;
        const double padTop = 5;
        const double padBottom = 3;
        var width = ActualWidth - padX * 2;
        var height = ActualHeight - padTop - padBottom;
        var min = values.Min();
        var max = values.Max();
        var span = max - min;
        // A nearly flat series stays a calm line in the middle instead of magnifying noise.
        var flat = span <= Math.Max(Math.Abs(max) * 0.02, double.Epsilon);
        var points = new Point[values.Count];
        for (var index = 0; index < values.Count; index++)
        {
            points[index] = new Point(
                padX + width * index / (values.Count - 1),
                padTop + (flat ? height / 2 : height - (values[index] - min) / span * height));
        }

        var line = new StreamGeometry();
        using (var stream = line.Open())
        {
            stream.BeginFigure(points[0], false, false);
            AddMonotoneCurve(stream, points);
        }
        line.Freeze();

        var area = new StreamGeometry();
        var bottom = padTop + height + padBottom;
        using (var stream = area.Open())
        {
            stream.BeginFigure(new Point(points[0].X, bottom), true, true);
            stream.LineTo(points[0], false, false);
            AddMonotoneCurve(stream, points);
            stream.LineTo(new Point(points[^1].X, bottom), false, false);
        }
        area.Freeze();

        var color = Stroke is SolidColorBrush solid ? solid.Color : Colors.SteelBlue;
        var fade = new LinearGradientBrush(
            Color.FromArgb(56, color.R, color.G, color.B),
            Color.FromArgb(0, color.R, color.G, color.B),
            90);
        fade.Freeze();
        context.DrawGeometry(fade, null, area);
        var pen = new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        context.DrawGeometry(null, pen, line);
        context.DrawEllipse(Stroke, null, points[^1], 2.5, 2.5);
    }

    /// <summary>Averages consecutive values into at most <paramref name="maximum"/> buckets; the last value is kept as is.</summary>
    public static IReadOnlyList<double> Downsample(IReadOnlyList<double> values, int maximum)
    {
        if (values.Count <= maximum) return values;
        var result = new double[maximum];
        for (var bucket = 0; bucket < maximum - 1; bucket++)
        {
            var from = bucket * (values.Count - 1) / (maximum - 1);
            var to = Math.Max(from + 1, (bucket + 1) * (values.Count - 1) / (maximum - 1));
            double sum = 0;
            for (var index = from; index < to; index++) sum += values[index];
            result[bucket] = sum / (to - from);
        }
        result[^1] = values[^1];
        return result;
    }

    /// <summary>Fritsch–Carlson monotone cubic through the points, as Bézier segments.</summary>
    internal static void AddMonotoneCurve(StreamGeometryContext stream, IReadOnlyList<Point> points)
    {
        var count = points.Count;
        var slopes = new double[count - 1];
        for (var index = 0; index < count - 1; index++)
            slopes[index] = (points[index + 1].Y - points[index].Y) / (points[index + 1].X - points[index].X);
        var tangents = new double[count];
        tangents[0] = slopes[0];
        tangents[^1] = slopes[^1];
        for (var index = 1; index < count - 1; index++)
            tangents[index] = slopes[index - 1] * slopes[index] <= 0 ? 0 : (slopes[index - 1] + slopes[index]) / 2;
        for (var index = 0; index < count - 1; index++)
        {
            if (slopes[index] == 0)
            {
                tangents[index] = tangents[index + 1] = 0;
                continue;
            }
            var a = tangents[index] / slopes[index];
            var b = tangents[index + 1] / slopes[index];
            var length = a * a + b * b;
            if (length <= 9) continue;
            var scale = 3 / Math.Sqrt(length);
            tangents[index] = scale * a * slopes[index];
            tangents[index + 1] = scale * b * slopes[index];
        }
        for (var index = 0; index < count - 1; index++)
        {
            var start = points[index];
            var end = points[index + 1];
            var third = (end.X - start.X) / 3;
            stream.BezierTo(
                new Point(start.X + third, start.Y + tangents[index] * third),
                new Point(end.X - third, end.Y - tangents[index + 1] * third),
                end,
                true,
                true);
        }
    }
}


/// <summary>
/// MuseRAM's own memory over the last 30 seconds, Task Manager style: newest at the right,
/// gliding left. While the page is open it gets a point a second; before that, the readings the
/// background sampler takes anyway (every 3 to 15 seconds) are kept, so opening the page shows
/// how the figure rose when the window opened instead of starting from nothing.
/// The solid line is the private working set; a lighter line under it is the part in use, where
/// known (live points only), so the gap between them is what the .NET heap could hand back.
/// A dashed line marks the average from the tray.
/// The curves are rebuilt once a second while shown and not at all while hidden; between points
/// only a translate transform is animated, which the render thread moves on its own.
/// </summary>
public sealed class HealthSelfLiveChart : FrameworkElement
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Glide = TimeSpan.FromSeconds(1);
    // Enough for 30 seconds at one point a second, plus the smoothing reach and slack.
    private const int Capacity = 64;
    private const double MinimumScale = 16d * 1024 * 1024;
    // Memory moves in steps (a collection, a burst of allocations); drawn as is, every step is a
    // hard corner. The line is softened over a few seconds; the figure beside it stays exact.
    private const double SmoothingSeconds = 1.5;
    private const int GlideFrameRate = 15;

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke), typeof(Brush), typeof(HealthSelfLiveChart),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender, (owner, _) => ((HealthSelfLiveChart)owner).DrawTrace(false)));
    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush), typeof(Brush), typeof(HealthSelfLiveChart),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>Behind the tray label, so it stays readable where the trace passes under it.</summary>
    public static readonly DependencyProperty LabelBackgroundProperty = DependencyProperty.Register(
        nameof(LabelBackground), typeof(Brush), typeof(HealthSelfLiveChart),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));
    /// <summary>Label of the tray line: {0} the formatted average.</summary>
    public static readonly DependencyProperty TrayFormatProperty = DependencyProperty.Register(
        nameof(TrayFormat), typeof(string), typeof(HealthSelfLiveChart),
        new FrameworkPropertyMetadata("{0}", FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly DrawingVisual _trace = new();
    // The tray label, above the trace.
    private readonly DrawingVisual _overlay = new();
    private readonly TranslateTransform _shift = new();
    // Ring of readings: time (UTC ticks), total, and the reclaimable part (NaN where unknown).
    private readonly long[] _times = new long[Capacity];
    private readonly double[] _totals = new double[Capacity];
    private readonly double[] _reclaimables = new double[Capacity];
    private int _count;
    private int _next;
    private double? _trayAverage;
    // Top of the vertical scale: jumps up at once, eases down, so the lines do not lurch.
    private double _scale;

    public HealthSelfLiveChart()
    {
        ClipToBounds = true;
        _trace.Transform = _shift;
        AddVisualChild(_trace);
        AddVisualChild(_overlay);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) DrawTrace(false);
            else StopGlide();
        };
    }

    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush LabelBrush { get => (Brush)GetValue(LabelBrushProperty); set => SetValue(LabelBrushProperty, value); }
    public Brush LabelBackground { get => (Brush)GetValue(LabelBackgroundProperty); set => SetValue(LabelBackgroundProperty, value); }
    public string TrayFormat { get => (string)GetValue(TrayFormatProperty); set => SetValue(TrayFormatProperty, value); }

    public int Count => _count;

    /// <summary>Average memory from the tray, drawn as a dashed reference; null hides it.</summary>
    public double? TrayAverage
    {
        get => _trayAverage;
        set
        {
            if (_trayAverage == value) return;
            _trayAverage = value;
            InvalidateVisual();
        }
    }

    protected override int VisualChildrenCount => 2;

    protected override Visual GetVisualChild(int index) => index switch
    {
        0 => _trace,
        1 => _overlay,
        _ => throw new ArgumentOutOfRangeException(nameof(index))
    };

    private double PixelsPerSecond => ActualWidth / Window.TotalSeconds;

    /// <summary>
    /// Adds a reading; <paramref name="reclaimable"/> is NaN when not known. While hidden it is
    /// only stored; while shown the trace is redrawn and glides one second's width.
    /// </summary>
    public void Add(DateTimeOffset time, double total, double reclaimable)
    {
        if (total <= 0) return;
        _times[_next] = time.UtcTicks;
        _totals[_next] = total;
        _reclaimables[_next] = double.IsNaN(reclaimable) ? double.NaN : Math.Clamp(reclaimable, 0, total);
        _next = (_next + 1) % Capacity;
        _count = Math.Min(Capacity, _count + 1);
        if (IsVisible) DrawTrace(true);
    }

    private int Slot(int index) => (_next - _count + index + Capacity) % Capacity;

    private void StopGlide()
    {
        _shift.BeginAnimation(TranslateTransform.XProperty, null);
        _shift.X = 0;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        DrawTrace(false);
    }

    private double Y(double value) => ActualHeight - 2 - value / _scale * (ActualHeight - 6);

    /// <param name="glide">True for a new live point: ease the scale and slide in over the next second.</param>
    private void DrawTrace(bool glide)
    {
        if (!IsVisible) return;
        var now = DateTimeOffset.UtcNow.UtcTicks;
        var oldest = now - Window.Ticks - TimeSpan.TicksPerSecond * 20;
        var first = 0;
        while (first < _count && _times[Slot(first)] < oldest) first++;

        var target = 0d;
        for (var index = first; index < _count; index++) target = Math.Max(target, _totals[Slot(index)]);
        if (_trayAverage is { } tray) target = Math.Max(target, tray);
        target = Math.Max(target * 1.2, MinimumScale);
        _scale = !glide || target >= _scale || _scale <= 0 ? target : _scale + (target - _scale) * 0.25;
        InvalidateVisual();

        // Drawn one glide ahead, so sliding by that much over the next second keeps time.
        var pixels = PixelsPerSecond;
        var lead = glide && MotionPolicy.Current.IsEnabled ? pixels * Glide.TotalSeconds : 0;
        double X(long ticks) => ActualWidth - 1 + lead - (now - ticks) / (double)TimeSpan.TicksPerSecond * pixels;

        using (var context = _trace.RenderOpen())
        {
            var visible = _count - first;
            if (visible >= 2 && ActualWidth > 8 && ActualHeight > 8)
            {
                var totals = new Point[visible];
                for (var index = 0; index < visible; index++)
                {
                    var slot = Slot(first + index);
                    totals[index] = new Point(X(_times[slot]), Y(Smoothed(first + index, first, _count, inUse: false)));
                }
                // The in-use line covers the newest run of points that know their reclaimable part.
                var known = 0;
                while (known < visible && !double.IsNaN(_reclaimables[Slot(_count - 1 - known)])) known++;
                if (known >= 2)
                {
                    var used = new Point[known];
                    for (var index = 0; index < known; index++)
                    {
                        var slot = Slot(_count - known + index);
                        used[index] = new Point(X(_times[slot]), Y(Smoothed(
                            _count - known + index, _count - known, _count, inUse: true)));
                    }
                    var color = Stroke is SolidColorBrush solid ? solid.Color : Colors.SteelBlue;
                    var light = new SolidColorBrush(Color.FromArgb(110, color.R, color.G, color.B));
                    light.Freeze();
                    context.DrawGeometry(null, Pen(light, 1.5), Curve(used));
                }
                context.DrawGeometry(null, Pen(Stroke, 2), Curve(totals));
            }
        }

        if (lead > 0)
        {
            var slide = new DoubleAnimation(0, -lead, Glide);
            // A few pixels a second needs nowhere near the display rate; each frame is UI-thread work.
            Timeline.SetDesiredFrameRate(slide, GlideFrameRate);
            _shift.BeginAnimation(TranslateTransform.XProperty, slide);
        }
        else
        {
            StopGlide();
        }
    }

    /// <summary>
    /// Gaussian average by time around point <paramref name="index"/>, over points in
    /// [<paramref name="from"/>, <paramref name="to"/>), of the total or, with <paramref name="inUse"/>, the part in use. Background readings 3 to 15 seconds apart
    /// barely touch each other; live points a second apart blend over two or three neighbours.
    /// </summary>
    private double Smoothed(int index, int from, int to, bool inUse)
    {
        var center = _times[Slot(index)];
        var reach = (long)(SmoothingSeconds * 3 * TimeSpan.TicksPerSecond);
        double sum = 0, weights = 0;
        for (var other = index; other >= from; other--)
        {
            var slot = Slot(other);
            var distance = center - _times[slot];
            if (distance > reach) break;
            var seconds = distance / (double)TimeSpan.TicksPerSecond / SmoothingSeconds;
            var weight = Math.Exp(-0.5 * seconds * seconds);
            sum += (inUse ? _totals[slot] - _reclaimables[slot] : _totals[slot]) * weight;
            weights += weight;
        }
        for (var other = index + 1; other < to; other++)
        {
            var slot = Slot(other);
            var distance = _times[slot] - center;
            if (distance > reach) break;
            var seconds = distance / (double)TimeSpan.TicksPerSecond / SmoothingSeconds;
            var weight = Math.Exp(-0.5 * seconds * seconds);
            sum += (inUse ? _totals[slot] - _reclaimables[slot] : _totals[slot]) * weight;
            weights += weight;
        }
        return sum / weights;
    }

    private static Pen Pen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    private static StreamGeometry Curve(IReadOnlyList<Point> points)
    {
        var geometry = new StreamGeometry();
        using (var stream = geometry.Open())
        {
            stream.BeginFigure(points[0], false, false);
            HealthSparkline.AddMonotoneCurve(stream, points);
        }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>The tray reference stays put while the trace slides under its label.</summary>
    protected override void OnRender(DrawingContext context)
    {
        using var overlay = _overlay.RenderOpen();
        if (_trayAverage is not { } tray || ActualWidth <= 8 || ActualHeight <= 8) return;
        if (_scale <= 0) _scale = Math.Max(tray * 1.2, MinimumScale);
        var y = Math.Round(Y(tray)) + 0.5;
        var dash = new Pen(LabelBrush, 1) { DashStyle = new DashStyle(new[] { 3d, 3d }, 0) };
        dash.Freeze();
        context.DrawLine(dash, new Point(0, y), new Point(ActualWidth, y));
        var label = HealthChartText.Format(this, this,
            string.Format(CultureInfo.CurrentCulture, TrayFormat, DisplayFormat.Bytes((long)tray)), LabelBrush, 10);
        // Above the line when there is room, otherwise just below it.
        var labelY = y - label.Height - 1 >= 0 ? y - label.Height - 1 : y + 2;
        overlay.DrawRoundedRectangle(LabelBackground, null, new Rect(0, labelY, label.Width + 6, label.Height), 3, 3);
        overlay.DrawText(label, new Point(3, labelY));
    }
}
