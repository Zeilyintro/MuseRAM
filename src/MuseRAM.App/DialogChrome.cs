using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Button = System.Windows.Controls.Button;
using Control = System.Windows.Controls.Control;
using Brushes = System.Windows.Media.Brushes;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Path = System.Windows.Shapes.Path;

namespace MuseRAM.App;

/// <summary>
/// Shared frame for every MuseRAM dialog: a rounded card with a soft shadow, a title row with a
/// close button, drag-to-move and a short fade-and-scale entrance. Dialog bodies stay unchanged.
/// </summary>
public static class DialogChrome
{
    /// <summary>Transparent margin around the card that leaves room for its shadow.</summary>
    public const double ShadowMargin = 18;

    /// <summary>Fixed-height dialogs up to this height are treated as prompts and fit their content.</summary>
    public const double CompactDialogHeight = 320;

    public static void Apply(Window dialog)
    {
        dialog.SetResourceReference(Control.FontFamilyProperty, UiFont.ResourceKey);
        // A dialog is its own window and does not inherit the main window's pixel snapping and
        // text mode. Without them text lands on fractional pixels at 125% scaling and looks
        // blurred (screen capture 2026-11-23, MuseRAM-DevTools/poc/render/BlurProbe); the shadow
        // effect on the card was ruled out as the cause.
        dialog.UseLayoutRounding = true;
        dialog.SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(dialog, TextFormattingMode.Display);
        dialog.WindowStyle = WindowStyle.None;
        dialog.AllowsTransparency = true;
        dialog.Background = Brushes.Transparent;
        dialog.ResizeMode = ResizeMode.NoResize;
        GrowForShadow(dialog);

        var body = dialog.Content as UIElement;
        dialog.Content = null;
        if (body is FrameworkElement { Margin.Top: > 12 } framed)
        {
            // The title row now provides the top spacing.
            var margin = framed.Margin;
            framed.Margin = new Thickness(margin.Left, 4, margin.Right, margin.Bottom);
        }

        var header = CreateHeader(dialog);
        DockPanel.SetDock(header, Dock.Top);
        var layout = new DockPanel { LastChildFill = true };
        layout.Children.Add(header);
        if (body is not null) layout.Children.Add(body);

        // Clip children to the rounded card so list or table backgrounds cannot poke out.
        layout.SizeChanged += (_, e) =>
            layout.Clip = new RectangleGeometry(new Rect(e.NewSize), 11, 11);

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(ShadowMargin),
            Child = layout,
            RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
            Effect = new DropShadowEffect
            {
                BlurRadius = 28,
                ShadowDepth = 6,
                Direction = 270,
                Opacity = 0.18,
                Color = Colors.Black
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        dialog.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        dialog.Content = card;

        dialog.PreviewKeyDown += (_, e) => CloseOnEscape(dialog, e);
        dialog.Loaded += (_, _) => PlayEntrance(card);
    }

    private static FrameworkElement CreateHeader(Window dialog)
    {
        var header = new Grid { Margin = new Thickness(22, 16, 12, 0), Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new TextBlock
        {
            Text = dialog.Title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        header.Children.Add(title);

        var close = new Button
        {
            Width = 32,
            Height = 32,
            Padding = new Thickness(0),
            IsCancel = false,
            Content = new Path
            {
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Data = System.Windows.Application.Current?.TryFindResource("IconClose") as Geometry
            }
        };
        if (System.Windows.Application.Current?.TryFindResource("GhostIconButtonStyle") is Style style) close.Style = style;
        ((Path)close.Content).SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Control.Foreground))
        {
            Source = close
        });
        System.Windows.Automation.AutomationProperties.SetName(close, System.Windows.Application.Current?.TryFindResource("CloseWindow") as string ?? "Close");
        close.Click += (_, _) => dialog.Close();
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed || close.IsMouseOver) return;
            try { dialog.DragMove(); }
            catch (InvalidOperationException) { }
        };
        return header;
    }

    private static void GrowForShadow(Window dialog)
    {
        // Short prompts were sized for the old native frame; the card layout is more compact, so a
        // fixed small height would leave an empty band under the buttons. Let them fit the content.
        if (dialog.SizeToContent == SizeToContent.Manual && !double.IsNaN(dialog.Height) && dialog.Height <= CompactDialogHeight)
        {
            dialog.Height = double.NaN;
            dialog.SizeToContent = SizeToContent.Height;
        }
        var extra = ShadowMargin * 2;
        if (!double.IsNaN(dialog.Width)) dialog.Width += extra;
        if (!double.IsNaN(dialog.Height) && dialog.SizeToContent is not (SizeToContent.Height or SizeToContent.WidthAndHeight))
            dialog.Height += extra;
        if (dialog.MinWidth > 0) dialog.MinWidth += extra;
        if (dialog.MinHeight > 0) dialog.MinHeight += extra;
        if (!double.IsInfinity(dialog.MaxWidth)) dialog.MaxWidth += extra;
        if (!double.IsInfinity(dialog.MaxHeight)) dialog.MaxHeight += extra;
    }

    private static void CloseOnEscape(Window dialog, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled) return;
        // Let an open drop-down consume Escape first.
        if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox { IsDropDownOpen: true }) return;
        e.Handled = true;
        dialog.Close();
    }

    private static void PlayEntrance(Border card)
    {
        if (!MotionPolicy.Current.IsEnabled) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        card.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        var scale = (ScaleTransform)card.RenderTransform;
        var grow = new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }
}
