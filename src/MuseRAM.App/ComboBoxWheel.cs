using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ComboBox = System.Windows.Controls.ComboBox;

namespace MuseRAM.App;

/// <summary>
/// A closed ComboBox should not change its value under the mouse wheel; it hands the wheel to
/// its parent so the surrounding page keeps scrolling. Lives in a style, so it is an attached
/// behaviour rather than a window event handler.
/// </summary>
public static class ComboBoxWheel
{
    public static readonly DependencyProperty ForwardToParentProperty = DependencyProperty.RegisterAttached(
        "ForwardToParent", typeof(bool), typeof(ComboBoxWheel),
        new PropertyMetadata(false, OnForwardToParentChanged));

    public static bool GetForwardToParent(DependencyObject element) => (bool)element.GetValue(ForwardToParentProperty);

    public static void SetForwardToParent(DependencyObject element, bool value) => element.SetValue(ForwardToParentProperty, value);

    private static void OnForwardToParentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ComboBox comboBox) return;
        comboBox.PreviewMouseWheel -= ComboBox_OnPreviewMouseWheel;
        if ((bool)e.NewValue) comboBox.PreviewMouseWheel += ComboBox_OnPreviewMouseWheel;
    }

    private static void ComboBox_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ComboBox comboBox || comboBox.IsDropDownOpen) return;

        e.Handled = true;
        if (VisualTreeHelper.GetParent(comboBox) is not UIElement parent) return;

        parent.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = Mouse.MouseWheelEvent,
            Source = comboBox
        });
    }
}
