using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace MuseRAM.App;

/// <summary>
/// Message shown before the main window exists (failed update, second instance). It uses the
/// same dialog frame and button styles as the rest of the app, with the palette for the
/// requested light or dark mode applied locally because the main window has not themed yet.
/// </summary>
internal static class StartupThemedDialog
{
    public static void Show(string title, string message, string buttonText, bool light, bool error = false, ThemeFamily family = ThemeFamily.Blue)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = true,
            Topmost = true
        };
        foreach (var (key, color) in ThemePalette.For(family, light))
            dialog.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));

        var icon = new TextBlock
        {
            Text = error ? "" : "",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.SetResourceReference(TextBlock.ForegroundProperty, error ? "UltimateBrush" : "AccentBrush");
        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            VerticalAlignment = VerticalAlignment.Top,
            Child = icon
        };
        badge.SetResourceReference(Border.BackgroundProperty, error ? "DangerSoftBrush" : "AccentSoftBrush");

        var messageText = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            VerticalAlignment = VerticalAlignment.Center
        };
        messageText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(badge);
        Grid.SetColumn(messageText, 2);
        body.Children.Add(messageText);

        var confirm = new Button
        {
            Content = buttonText,
            MinWidth = 96,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0),
            IsDefault = true
        };
        if (System.Windows.Application.Current?.TryFindResource("PrimaryButtonStyle") is Style primary) confirm.Style = primary;
        confirm.Click += (_, _) => dialog.Close();

        var content = new StackPanel { Margin = new Thickness(22, 18, 22, 20) };
        content.Children.Add(body);
        content.Children.Add(confirm);
        dialog.Content = content;
        InputModality.Attach(dialog);
        DialogChrome.Apply(dialog);
        _ = dialog.ShowDialog();
    }
}
