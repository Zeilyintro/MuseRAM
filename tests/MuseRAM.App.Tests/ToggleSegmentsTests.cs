using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CheckBox = System.Windows.Controls.CheckBox;

namespace MuseRAM.App.Tests;

public sealed class ToggleSegmentsTests
{
    /// <summary>2026-12-22: a mouse press moved the pill but raised no Click, so switches whose handler listens to Click looked changed and were never saved.</summary>
    [Fact]
    public void MousePressChangesTheStateOnceAndRaisesClickLikeACheckBox()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var source = new CheckBox { IsChecked = true };
                var box = new CheckBox { Template = new ControlTemplate(typeof(CheckBox)) { VisualTree = new FrameworkElementFactory(typeof(ToggleSegments)) } };
                box.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new System.Windows.Data.Binding("IsChecked") { Source = source, Mode = BindingMode.OneWay });
                box.Measure(new System.Windows.Size(200, 40));
                box.Arrange(new Rect(0, 0, 200, 40));
                var segments = (UIElement)VisualTreeHelper.GetChild(box, 0);
                int clicks = 0, changes = 0;
                box.Click += (_, _) => { clicks++; Assert.False(box.IsChecked); };
                box.Unchecked += (_, _) => changes++;
                // Without a window the position reads (0, 0): the "Off" half.
                void Press()
                {
                    foreach (var routed in new[] { UIElement.MouseLeftButtonDownEvent, UIElement.MouseLeftButtonUpEvent })
                        segments.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = routed });
                }
                Press();
                Assert.Equal((false, 1, 1), (box.IsChecked, clicks, changes));
                // "Off" pressed again changes nothing, and a bound state is still bound.
                Press();
                Assert.Equal((1, 1), (clicks, changes));
                Assert.NotNull(BindingOperations.GetBindingExpression(box, System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty));
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(failure);
    }
}
