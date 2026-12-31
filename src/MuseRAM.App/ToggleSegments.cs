using System.Globalization;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using Pen = System.Windows.Media.Pen;
using FontFamily = System.Windows.Media.FontFamily;
using MediaFlowDirection = System.Windows.FlowDirection;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>Custom texts for a two-way toggle; unset means the standard Off / On.</summary>
public static class ToggleLabels
{
    public static readonly DependencyProperty OffProperty = DependencyProperty.RegisterAttached(
        "Off", typeof(string), typeof(ToggleLabels), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty OnProperty = DependencyProperty.RegisterAttached(
        "On", typeof(string), typeof(ToggleLabels), new FrameworkPropertyMetadata(null));

    public static string? GetOff(DependencyObject element) => (string?)element.GetValue(OffProperty);
    public static void SetOff(DependencyObject element, string? value) => element.SetValue(OffProperty, value);
    public static string? GetOn(DependencyObject element) => (string?)element.GetValue(OnProperty);
    public static void SetOn(DependencyObject element, string? value) => element.SetValue(OnProperty, value);
}

/// <summary>
/// Two-segment Off | On control drawn inside a CheckBox template, replacing the switch. Each
/// segment sets its own state when clicked (so clicking "Off" never turns it on), and the white
/// pill slides between them. An indeterminate CheckBox shows no pill.
/// </summary>
public sealed class ToggleSegments : FrameworkElement
{
    private const double ControlHeight = 30;
    private const double Inset = 3;
    private const double SegmentPadding = 12;
    private const double FontSize = 12.5;

    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool?), typeof(ToggleSegments),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIsOnChanged));

    public static readonly DependencyProperty OffLabelProperty = RegisterText(nameof(OffLabel));
    public static readonly DependencyProperty OnLabelProperty = RegisterText(nameof(OnLabel));
    public static readonly DependencyProperty DefaultOffLabelProperty = RegisterText(nameof(DefaultOffLabel));
    public static readonly DependencyProperty DefaultOnLabelProperty = RegisterText(nameof(DefaultOnLabel));

    public static readonly DependencyProperty TrackBrushProperty = RegisterBrush(nameof(TrackBrush));
    public static readonly DependencyProperty SelectionBrushProperty = RegisterBrush(nameof(SelectionBrush));
    public static readonly DependencyProperty TextBrushProperty = RegisterBrush(nameof(TextBrush));
    public static readonly DependencyProperty MutedBrushProperty = RegisterBrush(nameof(MutedBrush));

    public static readonly DependencyProperty ShowFocusProperty = DependencyProperty.Register(
        nameof(ShowFocus), typeof(bool), typeof(ToggleSegments),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    // Pill position: 0 = Off, 1 = On.
    private static readonly DependencyProperty PositionProperty = DependencyProperty.Register(
        "Position", typeof(double), typeof(ToggleSegments),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private int _hover = -1;
    private int _pressed = -1;

    static ToggleSegments()
    {
        CursorProperty.OverrideMetadata(typeof(ToggleSegments), new FrameworkPropertyMetadata(Cursors.Hand));
    }

    public bool? IsOn { get => (bool?)GetValue(IsOnProperty); set => SetValue(IsOnProperty, value); }
    public string? OffLabel { get => (string?)GetValue(OffLabelProperty); set => SetValue(OffLabelProperty, value); }
    public string? OnLabel { get => (string?)GetValue(OnLabelProperty); set => SetValue(OnLabelProperty, value); }
    public string? DefaultOffLabel { get => (string?)GetValue(DefaultOffLabelProperty); set => SetValue(DefaultOffLabelProperty, value); }
    public string? DefaultOnLabel { get => (string?)GetValue(DefaultOnLabelProperty); set => SetValue(DefaultOnLabelProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedBrush { get => (Brush)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }
    public bool ShowFocus { get => (bool)GetValue(ShowFocusProperty); set => SetValue(ShowFocusProperty, value); }

    private string Label(int index) =>
        (index == 0 ? (string.IsNullOrEmpty(OffLabel) ? DefaultOffLabel : OffLabel)
                    : (string.IsNullOrEmpty(OnLabel) ? DefaultOnLabel : OnLabel)) ?? string.Empty;

    /// <summary>Width of one segment for the given label widths. Exposed for tests.</summary>
    public static double SegmentWidth(double offTextWidth, double onTextWidth) =>
        Math.Ceiling(Math.Max(offTextWidth, onTextWidth) + 2 * SegmentPadding);

    protected override Size MeasureOverride(Size availableSize)
    {
        var segment = SegmentWidth(Text(0, false).WidthIncludingTrailingWhitespace, Text(1, false).WidthIncludingTrailingWhitespace);
        return new Size(2 * segment + 2 * Inset, ControlHeight);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var segment = (ActualWidth - 2 * Inset) / 2;
        if (!(segment > 0)) return;
        drawingContext.DrawRoundedRectangle(TrackBrush, null, new Rect(0, 0, ActualWidth, ControlHeight), 8, 8);

        var state = IsOn;
        if (state is not null)
        {
            var pill = new Rect(Inset + (double)GetValue(PositionProperty) * segment, Inset, segment, ControlHeight - 2 * Inset);
            var shadow = new SolidColorBrush(Color.FromArgb(0x22, 0, 0, 0));
            drawingContext.DrawRoundedRectangle(shadow, null, new Rect(pill.X, pill.Y + 1, pill.Width, pill.Height), 6, 6);
            drawingContext.DrawRoundedRectangle(SelectionBrush, null, pill, 6, 6);
        }

        for (var index = 0; index < 2; index++)
        {
            var selected = state is not null && (index == 1) == state.Value;
            var text = Text(index, selected);
            text.SetForegroundBrush(selected || index == _hover ? TextBrush : MutedBrush);
            drawingContext.DrawText(text, new Point(
                Inset + index * segment + (segment - text.WidthIncludingTrailingWhitespace) / 2,
                (ControlHeight - text.Height) / 2));
        }

        if (ShowFocus && InputModality.GetIsKeyboardMode(this))
            drawingContext.DrawRoundedRectangle(null, new Pen(TextBrush, 1), new Rect(0.5, 0.5, ActualWidth - 1, ControlHeight - 1), 8, 8);
    }

    private FormattedText Text(int index, bool selected) => new(
        Label(index),
        CultureInfo.CurrentUICulture,
        MediaFlowDirection.LeftToRight,
        new Typeface(UiFont.Family, FontStyles.Normal,
            selected ? FontWeights.SemiBold : FontWeights.Medium, FontStretches.Normal),
        FontSize,
        TextBrush,
        VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private int SegmentAt(Point point) => point.X < ActualWidth / 2 ? 0 : 1;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hover = SegmentAt(e.GetPosition(this));
        if (hover == _hover) return;
        _hover = hover;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        _pressed = -1;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // Take the press away from the CheckBox so a click never simply flips the value.
        _pressed = SegmentAt(e.GetPosition(this));
        (TemplatedParent as UIElement)?.Focus();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var pressed = _pressed;
        _pressed = -1;
        e.Handled = true;
        if (pressed < 0 || pressed != SegmentAt(e.GetPosition(this))) return;
        if (TemplatedParent is ToggleButton { IsEnabled: true } owner)
        {
            var wanted = pressed == 1;
            if (owner.IsChecked == wanted) return;
            // What a CheckBox does for a press it handles itself: change the state (keeping any
            // binding), then raise Click for the handlers that listen to it.
            owner.SetCurrentValue(ToggleButton.IsCheckedProperty, wanted);
            owner.RaiseEvent(new RoutedEventArgs(ToggleButton.ClickEvent, owner));
        }
    }

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (ToggleSegments)d;
        if (e.NewValue is not bool on) return;
        var target = on ? 1d : 0d;
        if (!control.IsLoaded || !MotionPolicy.Current.IsEnabled || e.OldValue is not bool)
        {
            control.BeginAnimation(PositionProperty, null);
            control.SetValue(PositionProperty, target);
            return;
        }
        control.BeginAnimation(PositionProperty, new DoubleAnimation(target, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private static DependencyProperty RegisterText(string name) => DependencyProperty.Register(
        name, typeof(string), typeof(ToggleSegments),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    private static DependencyProperty RegisterBrush(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(ToggleSegments),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));
}
