using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Forms = System.Windows.Forms;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Path = System.Windows.Shapes.Path;

namespace MuseRAM.App;

// Bottom-of-window notifications (sonner-style). Informational results go here instead of a
// modal dialog; confirmations that carry risk stay as dialogs.
public partial class MainWindow
{
    private const int MaximumVisibleToasts = 3;
    private static readonly TimeSpan ToastDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ToastWithActionsDuration = TimeSpan.FromSeconds(9);

    internal enum ToastKind { Info, Success, Warning, Error }

    internal sealed record ToastAction(string Label, Action Run, bool Primary = false);

    internal void ShowToast(
        string title,
        string? message = null,
        ToastKind kind = ToastKind.Info,
        IReadOnlyList<ToastAction>? actions = null)
    {
        // Nobody would see an in-window toast while MuseRAM sits in the tray.
        if (!IsVisible || WindowState == WindowState.Minimized || !FullShell.IsVisible)
        {
            ShowSystemNotification(title, message, kind);
            return;
        }

        while (ToastHost.Children.Count >= MaximumVisibleToasts && ToastHost.Children[0] is FrameworkElement oldest)
            ToastHost.Children.Remove(oldest);

        var toast = CreateToast(title, message, kind, actions ?? Array.Empty<ToastAction>(), out var close);
        var timer = new DispatcherTimer { Interval = actions is { Count: > 0 } ? ToastWithActionsDuration : ToastDuration };
        timer.Tick += (_, _) => DismissToast(toast, timer);
        close.Click += (_, _) => DismissToast(toast, timer);
        // Reading a toast should not race its timer.
        toast.MouseEnter += (_, _) => timer.Stop();
        toast.MouseLeave += (_, _) => timer.Start();
        foreach (var button in FindButtons(toast).Where(button => !ReferenceEquals(button, close)))
            button.Click += (_, _) => DismissToast(toast, timer);

        ToastHost.Children.Add(toast);
        timer.Start();
        if (!MotionPolicy.Current.IsEnabled) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        ((TranslateTransform)toast.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    private Border CreateToast(string title, string? message, ToastKind kind, IReadOnlyList<ToastAction> actions, out Button close)
    {
        var (geometry, foreground, background) = kind switch
        {
            ToastKind.Success => ("IconCircleCheck", "SuccessBrush", "SuccessSoftBrush"),
            ToastKind.Warning => ("IconAlertTriangle", "WarningBrush", "WarningSoftBrush"),
            ToastKind.Error => ("IconCircleX", "UltimateBrush", "DangerSoftBrush"),
            _ => ("IconInfo", "AccentBrush", "AccentSoftBrush")
        };
        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("LucideIconPathStyle"),
            Data = (System.Windows.Media.Geometry)FindResource(geometry),
            Width = 15,
            Height = 15,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, foreground);
        var badge = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Child = icon, VerticalAlignment = VerticalAlignment.Top };
        badge.SetResourceReference(Border.BackgroundProperty, background);

        var text = new StackPanel { Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        text.Children.Add(heading);
        if (!string.IsNullOrWhiteSpace(message))
        {
            var body = new TextBlock { Text = message, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
            body.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            text.Children.Add(body);
        }

        var tools = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var action in actions)
        {
            var button = new Button
            {
                Content = action.Label,
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                Margin = new Thickness(6, 0, 0, 0),
                FontSize = 12.5,
                Style = (Style)FindResource(action.Primary ? "PrimaryButtonStyle" : "ButtonStyle")
            };
            var run = action.Run;
            button.Click += (_, _) => run();
            tools.Children.Add(button);
        }
        close = new Button
        {
            Width = 26,
            Height = 26,
            Margin = new Thickness(6, 0, -4, 0),
            Style = (Style)FindResource("GhostIconButtonStyle"),
            Content = new Path
            {
                Width = 10,
                Height = 10,
                Stretch = Stretch.Uniform,
                StrokeThickness = 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Data = (Geometry)FindResource("IconClose")
            }
        };
        ((Path)close.Content).SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new System.Windows.Data.Binding(nameof(Foreground)) { Source = close });
        System.Windows.Automation.AutomationProperties.SetName(close, T("CloseWindow"));
        tools.Children.Add(close);

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.Children.Add(badge);
        Grid.SetColumn(text, 1);
        layout.Children.Add(text);
        Grid.SetColumn(tools, 2);
        layout.Children.Add(tools);

        var card = new Border
        {
            MinWidth = 340,
            MaxWidth = 520,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(14, 12, 12, 12),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Child = layout,
            RenderTransform = new TranslateTransform(),
            Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 6, Direction = 270, Opacity = 0.14, Color = Colors.Black }
        };
        card.SetResourceReference(Border.BackgroundProperty, "ToastBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(card, System.Windows.Automation.AutomationLiveSetting.Polite);
        System.Windows.Automation.AutomationProperties.SetName(card, string.IsNullOrWhiteSpace(message) ? title : $"{title} {message}");
        return card;
    }

    private void DismissToast(Border toast, DispatcherTimer timer)
    {
        timer.Stop();
        if (!ToastHost.Children.Contains(toast) || toast.Tag is "closing") return;
        toast.Tag = "closing";
        toast.IsHitTestVisible = false;
        if (!MotionPolicy.Current.IsEnabled)
        {
            ToastHost.Children.Remove(toast);
            return;
        }
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160));
        fade.Completed += (_, _) => ToastHost.Children.Remove(toast);
        ((TranslateTransform)toast.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(10, TimeSpan.FromMilliseconds(160)));
        toast.BeginAnimation(OpacityProperty, fade);
    }

    private void ShowSystemNotification(string title, string? message, ToastKind kind)
    {
        if (_trayIcon is null)
        {
            _ = _engineClient!.ShowNotificationAsync(new(title, message ?? title,
                Warning: kind == ToastKind.Warning, Error: kind == ToastKind.Error));
            return;
        }
        var icon = kind switch
        {
            ToastKind.Error => Forms.ToolTipIcon.Error,
            ToastKind.Warning => Forms.ToolTipIcon.Warning,
            _ => Forms.ToolTipIcon.Info
        };
        // Windows shows the balloon as a toast notification; an empty body is not allowed.
        _trayIcon.ShowBalloonTip(5000, title, string.IsNullOrWhiteSpace(message) ? title : message, icon);
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is Button button) yield return button;
            foreach (var nested in FindButtons(child)) yield return nested;
        }
    }
}
