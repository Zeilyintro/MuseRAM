using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MediaFlowDirection = System.Windows.FlowDirection;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>
/// Segmented button for the three built-in optimization profiles: one click selects a tier and
/// the highlight slides to it. The owner decides whether a requested tier is accepted.
/// </summary>
public sealed class ProfileTierSelector : FrameworkElement
{
    public const int TierCount = 3;

    private const double ControlHeight = 32;
    private const double Inset = 3;
    private const double OuterRadius = 7;
    private const double SegmentRadius = 5;
    private const double LabelFontSize = 12.5;

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex), typeof(int), typeof(ProfileTierSelector),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsRender, OnSelectedIndexChanged));

    public static readonly DependencyProperty LiteLabelProperty = RegisterLabel(nameof(LiteLabel));
    public static readonly DependencyProperty TurboLabelProperty = RegisterLabel(nameof(TurboLabel));
    public static readonly DependencyProperty UltimateLabelProperty = RegisterLabel(nameof(UltimateLabel));

    public static readonly DependencyProperty TrackBrushProperty = RegisterBrush(nameof(TrackBrush));
    public static readonly DependencyProperty HoverBrushProperty = RegisterBrush(nameof(HoverBrush));
    public static readonly DependencyProperty SelectionBrushProperty = RegisterBrush(nameof(SelectionBrush));
    public static readonly DependencyProperty SelectionTextBrushProperty = RegisterBrush(nameof(SelectionTextBrush));
    public static readonly DependencyProperty TextBrushProperty = RegisterBrush(nameof(TextBrush));
    public static readonly DependencyProperty MutedBrushProperty = RegisterBrush(nameof(MutedBrush));
    // Per-tier highlight colours (green / orange / red). Unset ones fall back to SelectionBrush.
    public static readonly DependencyProperty LiteBrushProperty = RegisterBrush(nameof(LiteBrush));
    public static readonly DependencyProperty TurboBrushProperty = RegisterBrush(nameof(TurboBrush));
    public static readonly DependencyProperty UltimateBrushProperty = RegisterBrush(nameof(UltimateBrush));

    // Highlight position in tier units (0..2); animated when the selection changes.
    private static readonly DependencyProperty PositionProperty = DependencyProperty.Register(
        "Position", typeof(double), typeof(ProfileTierSelector),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    private int _hoverIndex = -1;
    private int _pressedIndex = -1;

    static ProfileTierSelector()
    {
        FocusableProperty.OverrideMetadata(typeof(ProfileTierSelector), new FrameworkPropertyMetadata(true));
        FocusVisualStyleProperty.OverrideMetadata(typeof(ProfileTierSelector), new FrameworkPropertyMetadata(null));
        CursorProperty.OverrideMetadata(typeof(ProfileTierSelector), new FrameworkPropertyMetadata(Cursors.Hand));
        IsEnabledProperty.OverrideMetadata(typeof(ProfileTierSelector),
            new FrameworkPropertyMetadata(true, (d, _) => ((ProfileTierSelector)d).InvalidateVisual()));
    }

    public ProfileTierSelector()
    {
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Raised once per click or key press with the tier the user asked for.</summary>
    public event EventHandler<int>? TierCommitted;

    /// <summary>Selected built-in tier, or -1 when a custom profile is active.</summary>
    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public string LiteLabel { get => (string)GetValue(LiteLabelProperty); set => SetValue(LiteLabelProperty, value); }
    public string TurboLabel { get => (string)GetValue(TurboLabelProperty); set => SetValue(TurboLabelProperty, value); }
    public string UltimateLabel { get => (string)GetValue(UltimateLabelProperty); set => SetValue(UltimateLabelProperty, value); }

    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush HoverBrush { get => (Brush)GetValue(HoverBrushProperty); set => SetValue(HoverBrushProperty, value); }
    public Brush SelectionBrush { get => (Brush)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }
    public Brush SelectionTextBrush { get => (Brush)GetValue(SelectionTextBrushProperty); set => SetValue(SelectionTextBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedBrush { get => (Brush)GetValue(MutedBrushProperty); set => SetValue(MutedBrushProperty, value); }
    public Brush LiteBrush { get => (Brush)GetValue(LiteBrushProperty); set => SetValue(LiteBrushProperty, value); }
    public Brush TurboBrush { get => (Brush)GetValue(TurboBrushProperty); set => SetValue(TurboBrushProperty, value); }
    public Brush UltimateBrush { get => (Brush)GetValue(UltimateBrushProperty); set => SetValue(UltimateBrushProperty, value); }

    private double Position => (double)GetValue(PositionProperty);

    /// <summary>Colour of the highlight while it sits at, or slides between, tiers. Exposed for tests.</summary>
    public static System.Windows.Media.Color BlendTierColor(
        System.Windows.Media.Color lite, System.Windows.Media.Color turbo, System.Windows.Media.Color ultimate, double position)
    {
        position = double.IsNaN(position) ? 0 : Math.Clamp(position, 0, TierCount - 1);
        var (from, to, t) = position <= 1 ? (lite, turbo, position) : (turbo, ultimate, position - 1);
        byte Mix(byte a, byte b) => (byte)Math.Round(a + (b - a) * t);
        return System.Windows.Media.Color.FromArgb(Mix(from.A, to.A), Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    /// <summary>Maps a horizontal offset to the segment under it. Exposed for tests.</summary>
    public static int TierAt(double x, double width)
    {
        var segment = (width - 2 * Inset) / TierCount;
        if (!(segment > 0) || double.IsNaN(x)) return 0;
        return Math.Clamp((int)Math.Floor((x - Inset) / segment), 0, TierCount - 1);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 240 : availableSize.Width, ControlHeight);

    protected override AutomationPeer OnCreateAutomationPeer() => new TierSelectorAutomationPeer(this);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetHover(TierAt(e.GetPosition(this).X, ActualWidth));
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _pressedIndex = -1;
        SetHover(-1);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsEnabled) return;
        Focus();
        _pressedIndex = TierAt(e.GetPosition(this).X, ActualWidth);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var pressed = _pressedIndex;
        _pressedIndex = -1;
        // Like a button: the press and the release must land on the same segment.
        if (!IsEnabled || pressed < 0 || pressed != TierAt(e.GetPosition(this).X, ActualWidth)) return;
        e.Handled = true;
        Commit(pressed);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled) return;
        var current = SelectedIndex;
        int? target = e.Key switch
        {
            Key.Left or Key.Up => Math.Max(0, (current < 0 ? 1 : current) - 1),
            Key.Right or Key.Down => Math.Min(TierCount - 1, current + 1),
            Key.Home => 0,
            Key.End => TierCount - 1,
            _ => null
        };
        if (target is null) return;
        e.Handled = true;
        Commit(target.Value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var segment = (width - 2 * Inset) / TierCount;
        if (!(segment > 0)) return;
        if (!IsEnabled) drawingContext.PushOpacity(0.55);

        drawingContext.DrawRoundedRectangle(TrackBrush, null, new Rect(0, 0, width, ControlHeight), OuterRadius, OuterRadius);

        var selected = SelectedIndex;
        if (_hoverIndex >= 0 && _hoverIndex != selected)
            drawingContext.DrawRoundedRectangle(HoverBrush, null, SegmentRect(_hoverIndex, segment), SegmentRadius, SegmentRadius);
        if (selected >= 0)
            drawingContext.DrawRoundedRectangle(HighlightBrush(), null,
                SegmentRect(Math.Clamp(Position, 0, TierCount - 1), segment), SegmentRadius, SegmentRadius);

        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        for (var index = 0; index < TierCount; index++)
        {
            var isSelected = index == selected;
            var text = new FormattedText(
                Label(index),
                CultureInfo.CurrentUICulture,
                MediaFlowDirection.LeftToRight,
                new Typeface(UiFont.Family, FontStyles.Normal,
                    isSelected ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
                LabelFontSize,
                isSelected ? SelectionTextBrush : index == _hoverIndex ? TextBrush : MutedBrush,
                pixelsPerDip)
            {
                MaxTextWidth = Math.Max(1, segment - 8),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center
            };
            drawingContext.DrawText(text, new Point(Inset + index * segment + 4, (ControlHeight - text.Height) / 2));
        }

        if (IsKeyboardFocused && InputModality.GetIsKeyboardMode(this))
            drawingContext.DrawRoundedRectangle(null, new System.Windows.Media.Pen(TextBrush, 1),
                new Rect(0.5, 0.5, width - 1, ControlHeight - 1), OuterRadius, OuterRadius);
        if (!IsEnabled) drawingContext.Pop();
    }

    private Brush HighlightBrush()
    {
        if (LiteBrush is not SolidColorBrush { Color.A: > 0 } lite ||
            TurboBrush is not SolidColorBrush { Color.A: > 0 } turbo ||
            UltimateBrush is not SolidColorBrush { Color.A: > 0 } ultimate)
        {
            return SelectionBrush;
        }
        var brush = new SolidColorBrush(BlendTierColor(lite.Color, turbo.Color, ultimate.Color, Position));
        brush.Freeze();
        return brush;
    }

    private static Rect SegmentRect(double position, double segment) =>
        new(Inset + position * segment, Inset, segment, ControlHeight - 2 * Inset);

    private static void OnSelectedIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var selector = (ProfileTierSelector)d;
        var selected = (int)e.NewValue;
        if (selected < 0) return;
        // Slide only between two real tiers that are already on screen.
        var animate = (int)e.OldValue >= 0 && selector.IsLoaded && MotionPolicy.Current.IsEnabled;
        if (!animate)
        {
            selector.BeginAnimation(PositionProperty, null);
            selector.SetValue(PositionProperty, (double)selected);
            return;
        }
        selector.BeginAnimation(PositionProperty, new DoubleAnimation(selected, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private void Commit(int tier)
    {
        // The owner sets SelectedIndex once it accepts the change (it may ask for confirmation
        // first), so a rejected request simply leaves the highlight where it was.
        if (tier != SelectedIndex) TierCommitted?.Invoke(this, tier);
    }

    private void SetHover(int index)
    {
        if (_hoverIndex == index) return;
        _hoverIndex = index;
        InvalidateVisual();
    }

    private string Label(int index) => index switch
    {
        0 => LiteLabel,
        1 => TurboLabel,
        _ => UltimateLabel
    };

    private static DependencyProperty RegisterLabel(string name) => DependencyProperty.Register(
        name, typeof(string), typeof(ProfileTierSelector),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    private static DependencyProperty RegisterBrush(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(ProfileTierSelector),
        new FrameworkPropertyMetadata(Brushes.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    private sealed class TierSelectorAutomationPeer(ProfileTierSelector owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tab;

        protected override string GetClassNameCore() => nameof(ProfileTierSelector);

        protected override string GetItemStatusCore() =>
            owner.SelectedIndex >= 0 ? owner.Label(owner.SelectedIndex) : string.Empty;

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }
}
