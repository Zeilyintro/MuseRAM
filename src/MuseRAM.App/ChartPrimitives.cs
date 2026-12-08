using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>
/// One line in a chart tooltip: colour swatch, label, right-aligned value. When any row is
/// <paramref name="Emphasized"/>, the others are dimmed so the hovered part stands out while
/// the whole breakdown stays readable.
/// </summary>
public sealed record ChartTooltipRow(Brush Swatch, string Label, string Value, bool Emphasized = false)
{
    /// <summary>A part of the row above it (what "other" holds): no swatch, smaller, muted.</summary>
    public bool Nested { get; init; }
}

/// <summary>
/// Floating card that charts show next to the hovered data. It glides between positions and
/// fades in and out instead of jumping, which is what makes the hover feel continuous.
/// </summary>
public sealed class ChartTooltip : Border
{
    private readonly TextBlock _title = new() { FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
    private readonly Grid _rows = new();
    private readonly TranslateTransform _offset = new();
    private string _signature = string.Empty;

    public ChartTooltip()
    {
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(10, 8, 10, 8);
        BorderThickness = new Thickness(1);
        IsHitTestVisible = false;
        Opacity = 0;
        RenderTransform = _offset;
        Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Direction = 270, Opacity = 0.14, Color = Colors.Black };
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        SetResourceReference(BorderBrushProperty, "BorderBrush");
        _title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 18 });
        _rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var stack = new StackPanel();
        stack.Children.Add(_title);
        stack.Children.Add(_rows);
        Child = stack;
    }

    public bool IsShown { get; private set; }

    public void SetContent(string? title, IReadOnlyList<ChartTooltipRow> rows)
    {
        // Swatch identity is part of the key: a theme change swaps brushes under unchanged text.
        var signature = title + "|" + string.Join("|", rows.Select(row =>
            row.Label + "=" + row.Value + (row.Emphasized ? "!" : "") + (row.Nested ? "~" : "") + "#" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(row.Swatch)));
        var focused = rows.Any(row => row.Emphasized);
        if (signature == _signature) return;
        _signature = signature;

        _title.Text = title ?? string.Empty;
        _title.Visibility = string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
        _rows.Children.Clear();
        _rows.RowDefinitions.Clear();
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            _rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var top = index == 0 ? 0 : 4;
            var swatch = new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(3),
                Background = row.Swatch,
                Margin = new Thickness(0, top, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var label = new TextBlock { Text = row.Label, FontSize = 12.5, Margin = new Thickness(0, top, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, focused && row.Emphasized ? "TextBrush" : "MutedBrush");
            if (focused && row.Emphasized) label.FontWeight = FontWeights.SemiBold;
            var value = new TextBlock
            {
                Text = row.Value,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, top, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            value.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            if (row.Nested)
            {
                swatch.Background = System.Windows.Media.Brushes.Transparent;
                label.FontSize = value.FontSize = 12;
                label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                value.FontWeight = FontWeights.Normal;
                value.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                label.Margin = value.Margin = new Thickness(0, 2, 0, 0);
                swatch.Margin = new Thickness(0, 2, 8, 0);
            }
            else if (focused && !row.Emphasized)
            {
                swatch.Opacity = 0.45;
                label.Opacity = 0.7;
                value.Opacity = 0.55;
            }
            Place(swatch, index, 0);
            Place(label, index, 1);
            Place(value, index, 3);
        }
    }

    /// <summary>Moves the card's top-left corner to <paramref name="x"/>, <paramref name="y"/>.</summary>
    public void MoveTo(double x, double y)
    {
        x = Math.Round(x);
        y = Math.Round(y);
        if (!IsShown || !MotionPolicy.Current.IsEnabled)
        {
            _offset.BeginAnimation(TranslateTransform.XProperty, null);
            _offset.BeginAnimation(TranslateTransform.YProperty, null);
            _offset.X = x;
            _offset.Y = y;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _offset.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(x, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        _offset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(y, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
    }

    public void Present(bool visible)
    {
        if (IsShown == visible) return;
        IsShown = visible;
        if (!MotionPolicy.Current.IsEnabled)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = visible ? 1 : 0;
            return;
        }
        BeginAnimation(OpacityProperty, new DoubleAnimation(visible ? 1 : 0, TimeSpan.FromMilliseconds(visible ? 120 : 150)),
            HandoffBehavior.SnapshotAndReplace);
    }

    private void Place(UIElement element, int row, int column)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        _rows.Children.Add(element);
    }
}

/// <summary>
/// Base for drawn charts that show a <see cref="ChartTooltip"/> on hover. Subclasses draw in
/// OnRender and answer <see cref="FindHover"/>; this class owns the tooltip's placement.
/// </summary>
public abstract class HoverChart : FrameworkElement
{
    private const double PointerGap = 14;
    private readonly ChartTooltip _tooltip = new();
    private int _hoverIndex = -1;

    protected HoverChart()
    {
        AddVisualChild(_tooltip);
        AddLogicalChild(_tooltip);
    }

    /// <summary>Index of the hovered item, or -1.</summary>
    protected int HoverIndex => _hoverIndex;

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _tooltip : throw new ArgumentOutOfRangeException(nameof(index));

    protected override System.Collections.IEnumerator LogicalChildren => new[] { _tooltip }.GetEnumerator();

    protected override Size MeasureOverride(Size availableSize)
    {
        _tooltip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Size(0, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _tooltip.Arrange(new Rect(_tooltip.DesiredSize));
        return finalSize;
    }

    /// <summary>
    /// Returns the hovered item for a pointer position: its index, the tooltip content and the
    /// point the tooltip should sit next to (null to follow the pointer).
    /// </summary>
    protected abstract (int Index, string? Title, IReadOnlyList<ChartTooltipRow> Rows, Point? Anchor)? FindHover(Point position);

    private const double BelowGap = 8;

    /// <summary>
    /// True for charts too thin to hold the card (a single bar): the card then sits under the
    /// chart, centred on the hovered part, instead of beside it.
    /// </summary>
    protected virtual bool TooltipBelow => false;

    /// <summary>Called when the hovered item changes so the chart can redraw its highlight.</summary>
    protected virtual void OnHoverChanged() => InvalidateVisual();

    /// <summary>Re-evaluates the hover after the data changed under a still pointer.</summary>
    protected void RefreshHover()
    {
        if (IsMouseOver) UpdateHover(Mouse.GetPosition(this));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        // When scrolling slides the chart under a still pointer, WPF reports a move on every frame.
        // Following those rebuilt the card and switched the highlighted line mid-scroll (and the
        // trend chart's cached drawing with it). Only a pointer that moved in the window updates
        // the hover; content moving under it just puts the card away (2026-12-08).
        var inWindow = PresentationSource.FromVisual(this)?.RootVisual is IInputElement root ? e.GetPosition(root) : (Point?)null;
        if (inWindow is { } now && _lastPointerInWindow == now)
        {
            SetHoverIndex(-1);
            _tooltip.Present(false);
            return;
        }
        _lastPointerInWindow = inWindow;
        UpdateHover(e.GetPosition(this));
    }

    // Shared by every chart: a chart that slides in under a still pointer must not take it as a move.
    private static Point? _lastPointerInWindow;

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        SetHoverIndex(-1);
        _tooltip.Present(false);
    }

    private void UpdateHover(Point position)
    {
        var hover = FindHover(position);
        if (hover is null)
        {
            SetHoverIndex(-1);
            _tooltip.Present(false);
            return;
        }

        var (index, title, rows, anchor) = hover.Value;
        _tooltip.SetContent(title, rows);
        _tooltip.UpdateLayout();
        var size = _tooltip.DesiredSize;
        if (size.Width <= 0) size = _tooltip.RenderSize;
        var target = anchor ?? position;
        if (TooltipBelow)
        {
            // Thin strips: a card beside the target would sit on top of the neighbouring parts.
            var left = Math.Clamp(target.X - size.Width / 2, 0, Math.Max(0, ActualWidth - size.Width));
            _tooltip.MoveTo(left, ActualHeight + BelowGap);
            _tooltip.Present(true);
            SetHoverIndex(index);
            return;
        }
        // Prefer the right of the target; flip left when it would leave the chart.
        var x = target.X + PointerGap;
        if (x + size.Width > ActualWidth) x = target.X - PointerGap - size.Width;
        var y = target.Y - size.Height / 2;
        x = Math.Clamp(x, 0, Math.Max(0, ActualWidth - size.Width));
        y = Math.Clamp(y, 0, Math.Max(0, ActualHeight - size.Height));
        _tooltip.MoveTo(x, y);
        _tooltip.Present(true);
        SetHoverIndex(index);
    }

    private void SetHoverIndex(int index)
    {
        if (_hoverIndex == index) return;
        _hoverIndex = index;
        OnHoverChanged();
    }

    protected static DependencyProperty RegisterBrush<TOwner>(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(TOwner),
        new FrameworkPropertyMetadata(System.Windows.Media.Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    protected static DependencyProperty RegisterText<TOwner>(string name) => DependencyProperty.Register(
        name, typeof(string), typeof(TOwner),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));
}
