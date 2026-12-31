using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Point = System.Windows.Point;
using Panel = System.Windows.Controls.Panel;

namespace MuseRAM.App;

// Settings as a popup over the window (user-confirmed design, 2026-12-05): categories with a
// sliding highlight on the left, one category at a time on the right, and a search box that
// shows every matching row across categories. The rows themselves are the original settings
// page (SettingsPage / SettingsSections), unchanged.
public partial class MainWindow
{
    private const double SettingsDialogMaxWidth = 880;
    private const double SettingsDialogMaxHeight = 640;
    private const double SettingsDialogMargin = 24;

    private string _settingsCategory = "General";
    private bool _settingsOpen;
    private bool _settingsIndicatorPlaced;
    private bool _suppressSettingsSearch;
    // Rows hidden by a search, so clearing it restores exactly those (rows hidden by app logic stay hidden).
    private readonly HashSet<FrameworkElement> _settingsRowsHiddenBySearch = [];

    private ToggleButton[] SettingsCategoryButtons =>
    [
        SettingsAccountCategory, SettingsGeneralCategory, SettingsAppearanceCategory, SettingsOptimizationCategory,
        SettingsDataCategory, SettingsUpdatesCategory, SettingsFeedbackCategory, SettingsAboutCategory
    ];

    private FrameworkElement[] SettingsContents =>
    [
        SettingsAccountSection, SettingsGeneralSection, SettingsOptimizationSection, SettingsSystemCleanSection, SettingsAppearanceSection,
        SettingsUpdatesSection, SettingsDataSection, SettingsFeedbackSection, SettingsAboutPanel
    ];

    private FrameworkElement SettingsCategoryContent(string category) => category switch
    {
        "Account" => SettingsAccountSection,
        "Appearance" => SettingsAppearanceSection,
        "Optimization" => SettingsOptimizationSection,
        "Data" => SettingsDataSection,
        "Updates" => SettingsUpdatesSection,
        "Feedback" => SettingsFeedbackSection,
        "About" => SettingsAboutPanel,
        _ => SettingsGeneralSection
    };

    private void InitializeSettingsOverlay()
    {
        SettingsOverlay.SizeChanged += (_, _) => FitSettingsDialog();
        PreviewKeyDown += SettingsOverlay_OnPreviewKeyDown;
        InitializeFeedback();
        InitializeSystemClean();
        ShowSettingsCategory(_settingsCategory, animate: false);
    }

    private void SettingsOverlay_OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control && FullShell.IsVisible)
        {
            e.Handled = true;
            OpenSettings(category: null);
            return;
        }
        if (e.Key != Key.Escape || !_settingsOpen || IsSettingsDropDownOpen()) return;
        e.Handled = true;
        if (SettingsSearchBox.IsKeyboardFocused && SettingsSearchBox.Text.Length > 0)
        {
            SettingsSearchBox.Clear();
            return;
        }
        CloseSettings();
    }

    private bool IsSettingsDropDownOpen() =>
        LanguageBox.IsDropDownOpen || CloseBehaviorBox.IsDropDownOpen || UpdateFrequencyPopup.IsOpen;

    private void OpenSettings(string? category)
    {
        CloseAccountMenu(animate: false);
        HideNavBubble();
        if (category is not null) _settingsCategory = category;
        var wasOpen = _settingsOpen;
        _settingsOpen = true;
        SetSettingsSearchText(string.Empty);
        SettingsOverlay.Visibility = Visibility.Visible;
        FitSettingsDialog();
        ShowSettingsCategory(_settingsCategory, animate: wasOpen);
        if (wasOpen) return;
        SetOverlayValue(SettingsScrim, OpacityProperty, 0);
        AnimateOverlay(SettingsScrim, OpacityProperty, 1, 160);
        PopMotion.Play(SettingsDialog, upward: true);
        SettingsDialog.RenderTransformOrigin = new Point(0.5, 0.5);
    }

    private void CloseSettings()
    {
        if (!_settingsOpen) return;
        _settingsOpen = false;
        CloseManagedPopups();
        LanguageBox.IsDropDownOpen = false;
        CloseBehaviorBox.IsDropDownOpen = false;
        AnimateOverlay(SettingsScrim, OpacityProperty, 0, 140);
        PopMotion.PlayExit(SettingsDialog, () =>
        {
            if (!_settingsOpen) SettingsOverlay.Visibility = Visibility.Collapsed;
        });
    }

    private void SettingsClose_OnClick(object sender, RoutedEventArgs e) => CloseSettings();

    private void SettingsScrim_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        CloseSettings();
    }

    private void FitSettingsDialog()
    {
        SettingsDialog.Width = Math.Max(0, Math.Min(SettingsDialogMaxWidth, SettingsOverlay.ActualWidth - 2 * SettingsDialogMargin));
        SettingsDialog.Height = Math.Max(0, Math.Min(SettingsDialogMaxHeight, SettingsOverlay.ActualHeight - 2 * SettingsDialogMargin));
    }

    private void SettingsCategory_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string category }) return;
        SetSettingsSearchText(string.Empty);
        ShowSettingsCategory(category, animate: true);
    }

    private void ShowSettingsCategory(string category, bool animate)
    {
        _settingsCategory = category;
        RestoreRowsHiddenBySearch();
        var shown = SettingsCategoryContent(category);
        var changed = shown.Visibility != Visibility.Visible;
        foreach (var content in SettingsContents)
            content.Visibility = ReferenceEquals(content, shown) ||
                                 ReferenceEquals(content, SettingsSystemCleanSection) && category == "Optimization"
                ? Visibility.Visible
                : Visibility.Collapsed;
        SettingsNoResultsText.Visibility = Visibility.Collapsed;
        foreach (var button in SettingsCategoryButtons)
            button.IsChecked = string.Equals(button.Tag as string, category, StringComparison.Ordinal);
        SettingsScroll.ScrollToTop();
        if (animate && changed && IsLoaded) Reveal.Show(shown, rise: 6);
        _ = Dispatcher.BeginInvoke(() => UpdateSettingsCategoryIndicator(animate), DispatcherPriority.Loaded);
    }

    private void UpdateSettingsCategoryIndicator(bool animate)
    {
        var selected = SettingsCategoryButtons.FirstOrDefault(button => button.IsChecked == true);
        if (selected is null || !selected.IsVisible || selected.ActualHeight <= 0)
        {
            SettingsCategoryIndicator.Visibility = Visibility.Collapsed;
            _settingsIndicatorPlaced = false;
            return;
        }
        var origin = selected.TranslatePoint(new Point(0, 0), SettingsCategoryHighlightLayer);
        Canvas.SetLeft(SettingsCategoryIndicator, Math.Round(origin.X));
        SettingsCategoryIndicator.Width = selected.ActualWidth;
        SettingsCategoryIndicator.Height = selected.ActualHeight;
        var top = Math.Round(origin.Y);
        if (animate && _settingsIndicatorPlaced) AnimateOverlay(SettingsCategoryIndicator, Canvas.TopProperty, top, 220);
        else SetOverlayValue(SettingsCategoryIndicator, Canvas.TopProperty, top);
        SettingsCategoryIndicator.Visibility = Visibility.Visible;
        _settingsIndicatorPlaced = true;
    }

    private void SetSettingsSearchText(string text)
    {
        if (SettingsSearchBox.Text == text) return;
        _suppressSettingsSearch = true;
        SettingsSearchBox.Text = text;
        _suppressSettingsSearch = false;
    }

    private void SettingsSearchBox_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsSearch) return;
        var query = SettingsSearchBox.Text.Trim();
        if (query.Length == 0)
        {
            ShowSettingsCategory(_settingsCategory, animate: false);
            return;
        }

        RestoreRowsHiddenBySearch();
        foreach (var button in SettingsCategoryButtons) button.IsChecked = false;
        UpdateSettingsCategoryIndicator(animate: false);
        var any = false;
        foreach (var content in SettingsContents)
        {
            var rows = SettingRows(content).ToList();
            if (rows.Count == 0)
            {
                var match = SettingsSearch.Matches(SettingsSearch.TextOf(content), query);
                content.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                any |= match;
                continue;
            }
            // A matching section title (not its hint line) keeps the whole section.
            var titleMatch = content is Panel { Children.Count: > 0 } section &&
                             SettingsSearch.Descendants(section.Children[0]).Prepend(section.Children[0])
                                 .OfType<TextBlock>().FirstOrDefault() is { } title &&
                             SettingsSearch.Matches(title.Text, query);
            var visible = 0;
            foreach (var row in rows)
            {
                if (row.Visibility != Visibility.Visible) continue;
                if (titleMatch || SettingsSearch.Matches(SettingsSearch.TextOf(row), query))
                {
                    visible++;
                    continue;
                }
                row.Visibility = Visibility.Collapsed;
                _settingsRowsHiddenBySearch.Add(row);
            }
            content.Visibility = visible > 0 ? Visibility.Visible : Visibility.Collapsed;
            any |= visible > 0;
        }
        SettingsNoResultsText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroll.ScrollToTop();
    }

    private void RestoreRowsHiddenBySearch()
    {
        foreach (var row in _settingsRowsHiddenBySearch) row.Visibility = Visibility.Visible;
        _settingsRowsHiddenBySearch.Clear();
    }

    private IEnumerable<FrameworkElement> SettingRows(FrameworkElement content)
    {
        var rowStyle = TryFindResource("SettingRowStyle");
        var lastRowStyle = TryFindResource("SettingLastRowStyle");
        return SettingsSearch.Descendants(content).OfType<Border>()
            .Where(border => ReferenceEquals(border.Style, rowStyle) || ReferenceEquals(border.Style, lastRowStyle));
    }
}

/// <summary>Text matching for the settings search; kept apart so it can be tested without a window.</summary>
public static class SettingsSearch
{
    public static bool Matches(string text, string query) =>
        query.Length > 0 && text.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>All visible label text under an element (text blocks, runs and string content).</summary>
    public static string TextOf(DependencyObject root)
    {
        var parts = new List<string>();
        foreach (var node in Descendants(root).Prepend(root))
        {
            switch (node)
            {
                case TextBlock { Text: { Length: > 0 } text }:
                    parts.Add(text);
                    break;
                case ContentControl { Content: string { Length: > 0 } content }:
                    parts.Add(content);
                    break;
            }
        }
        return string.Join(" ", parts);
    }

    public static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
