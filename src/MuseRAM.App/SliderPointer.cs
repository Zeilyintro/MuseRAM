using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace MuseRAM.App;

/// <summary>
/// Pointer handling for the bar-style slider: pressing anywhere on the bar jumps straight to
/// that point and keeps following the pointer until release (instead of stepping by the large
/// change per click). Positions are measured on the drawn bar so value and fill line up.
/// </summary>
public static class SliderPointer
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SliderPointer), new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty IsDraggingProperty = DependencyProperty.RegisterAttached(
        "IsDragging", typeof(bool), typeof(SliderPointer), new PropertyMetadata(false));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsDragging(DependencyObject element) => (bool)element.GetValue(IsDraggingProperty);
    public static void SetIsDragging(DependencyObject element, bool value) => element.SetValue(IsDraggingProperty, value);

    /// <summary>Value under a horizontal position on the bar, snapped like the slider. Exposed for tests.</summary>
    public static double ValueAt(double x, double width, double minimum, double maximum, double snapStep)
    {
        var travel = Math.Max(1, width - 2 * SliderVisual.KnobInset);
        var fraction = Math.Clamp((x - SliderVisual.KnobInset) / travel, 0, 1);
        var value = minimum + fraction * (maximum - minimum);
        if (snapStep > 0) value = minimum + Math.Round((value - minimum) / snapStep) * snapStep;
        return Math.Clamp(value, minimum, maximum);
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider) return;
        slider.PreviewMouseLeftButtonDown -= OnDown;
        slider.PreviewMouseMove -= OnMove;
        slider.PreviewMouseLeftButtonUp -= OnUp;
        slider.LostMouseCapture -= OnLostCapture;
        if (!(bool)e.NewValue) return;
        slider.PreviewMouseLeftButtonDown += OnDown;
        slider.PreviewMouseMove += OnMove;
        slider.PreviewMouseLeftButtonUp += OnUp;
        slider.LostMouseCapture += OnLostCapture;
    }

    private static FrameworkElement? Bar(Slider slider) => slider.Template?.FindName("ThumbVisual", slider) as FrameworkElement;

    private static void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider || Bar(slider) is not { } bar) return;
        // Only presses on the bar row; the min / default / max row below has its own buttons.
        var point = e.GetPosition(bar);
        if (point.Y < -4 || point.Y > bar.ActualHeight + 4) return;
        slider.Focus();
        SetIsDragging(slider, true);
        slider.CaptureMouse();
        Apply(slider, bar, point.X);
        e.Handled = true;
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        if (sender is not Slider slider || !GetIsDragging(slider) || Bar(slider) is not { } bar) return;
        Apply(slider, bar, e.GetPosition(bar).X);
        e.Handled = true;
    }

    private static void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Slider slider || !GetIsDragging(slider)) return;
        SetIsDragging(slider, false);
        slider.ReleaseMouseCapture();
        e.Handled = true;
    }

    private static void OnLostCapture(object sender, MouseEventArgs e)
    {
        if (sender is Slider slider) SetIsDragging(slider, false);
    }

    private static void Apply(Slider slider, FrameworkElement bar, double x)
    {
        var step = slider.IsSnapToTickEnabled && slider.TickFrequency > 0 ? slider.TickFrequency : 0;
        var value = ValueAt(x, bar.ActualWidth, slider.Minimum, slider.Maximum, step);
        if (Math.Abs(slider.Value - value) > double.Epsilon) slider.Value = value;
    }
}
