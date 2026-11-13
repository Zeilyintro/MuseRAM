using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Size = System.Windows.Size;

namespace MuseRAM.App;

/// <summary>
/// The value a slider would have in its base profile. The slider template draws a tick at
/// that position and, once the value differs, shows "default N · Restore" under the rail.
/// </summary>
public static class SliderDefault
{
    public static readonly RoutedCommand ResetCommand = new(nameof(ResetCommand), typeof(SliderDefault));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.RegisterAttached(
        "Value", typeof(double), typeof(SliderDefault), new PropertyMetadata(double.NaN, OnValueChanged));

    public static readonly DependencyProperty IsModifiedProperty = DependencyProperty.RegisterAttached(
        "IsModified", typeof(bool), typeof(SliderDefault), new PropertyMetadata(false));

    private static readonly DependencyProperty HookedProperty = DependencyProperty.RegisterAttached(
        "Hooked", typeof(bool), typeof(SliderDefault), new PropertyMetadata(false));

    static SliderDefault()
    {
        CommandManager.RegisterClassCommandBinding(typeof(Slider), new CommandBinding(ResetCommand, OnReset, OnCanReset));
    }

    public static double GetValue(DependencyObject element) => (double)element.GetValue(ValueProperty);

    public static void SetValue(DependencyObject element, double value) => element.SetValue(ValueProperty, value);

    public static bool GetIsModified(DependencyObject element) => (bool)element.GetValue(IsModifiedProperty);

    public static void SetIsModified(DependencyObject element, bool value) => element.SetValue(IsModifiedProperty, value);

    /// <summary>Whether <paramref name="value"/> differs from the default by more than half a snap step.</summary>
    public static bool Differs(double value, double defaultValue, double step)
    {
        if (double.IsNaN(defaultValue) || double.IsNaN(value)) return false;
        var tolerance = step > 0 ? step / 2 : 0.005;
        return Math.Abs(value - defaultValue) > tolerance;
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Slider slider) return;
        if (!(bool)slider.GetValue(HookedProperty))
        {
            slider.SetValue(HookedProperty, true);
            slider.ValueChanged += (_, _) => Refresh(slider);
        }
        Refresh(slider);
    }

    private static void Refresh(Slider slider) =>
        SetIsModified(slider, Differs(slider.Value, GetValue(slider), slider.IsSnapToTickEnabled ? slider.TickFrequency : 0));

    private static void OnCanReset(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = sender is Slider { IsHitTestVisible: true } slider && GetIsModified(slider);

    private static void OnReset(object sender, ExecutedRoutedEventArgs e)
    {
        if (sender is not Slider slider || double.IsNaN(GetValue(slider))) return;
        slider.Value = Math.Clamp(GetValue(slider), slider.Minimum, slider.Maximum);
        slider.Focus();
    }
}

/// <summary>Small tick on a slider rail marking the base profile's value.</summary>
public sealed class SliderDefaultMarker : FrameworkElement
{
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), 0d);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 1d);
    public static readonly DependencyProperty DefaultValueProperty = Register(nameof(DefaultValue), double.NaN);

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(SliderDefaultMarker),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double DefaultValue { get => (double)GetValue(DefaultValueProperty); set => SetValue(DefaultValueProperty, value); }
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    /// <summary>Horizontal position of the tick, or null when there is nothing to mark. Exposed for tests.</summary>
    public static double? Offset(double minimum, double maximum, double value, double width)
    {
        if (double.IsNaN(value) || !(maximum > minimum) || width <= 0) return null;
        return Math.Clamp((value - minimum) / (maximum - minimum), 0, 1) * width;
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Offset(Minimum, Maximum, DefaultValue, ActualWidth) is not { } x) return;
        const double width = 3, height = 16;
        drawingContext.DrawRoundedRectangle(Fill, null,
            new Rect(x - width / 2, (ActualHeight - height) / 2, width, height), 1.5, 1.5);
    }

    private static DependencyProperty Register(string name, double fallback) => DependencyProperty.Register(
        name, typeof(double), typeof(SliderDefaultMarker),
        new FrameworkPropertyMetadata(fallback, FrameworkPropertyMetadataOptions.AffectsRender));
}
