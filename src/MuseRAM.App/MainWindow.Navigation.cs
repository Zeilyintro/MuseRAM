using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using MuseRAM.Core;
using MediaFlowDirection = System.Windows.FlowDirection;
using Point = System.Windows.Point;

namespace MuseRAM.App;

// Sidebar (collapse/expand, sliding active highlight, labels for the collapsed rail), page
// subtitles and the overview profile selector. Kept apart from MainWindow.xaml.cs because none
// of it touches optimization state directly.
public partial class MainWindow
{
    private static readonly TimeSpan NavBubbleFirstShowDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan NavBubbleHideDelay = TimeSpan.FromMilliseconds(90);

    private readonly DispatcherTimer _navBubbleShowTimer = new() { Interval = NavBubbleFirstShowDelay };
    private readonly DispatcherTimer _navBubbleHideTimer = new() { Interval = NavBubbleHideDelay };
    private FrameworkElement? _navBubbleTarget;
    private bool _navBubbleVisible;
    private bool _navIndicatorPlaced;

    private const double SidebarDefaultWidth = 232;
    private const double SidebarMinWidth = 188;
    private const double SidebarMaxWidth = 340;
    private double SidebarExpandedWidth =>
        _settings.SidebarWidth is { } saved ? Math.Clamp(saved, SidebarMinWidth, SidebarMaxWidth) : SidebarDefaultWidth;
    private const double SidebarCollapsedWidth = 60;
    // Below this content width the sidebar folds to the icon rail on its own; it unfolds again
    // (to the user's saved choice) once the window is wide enough.
    private const double SidebarAutoCollapseWidth = 1120;
    private bool _sidebarCollapsed;
    private bool? _windowWasNarrow;

    private ToggleButton[] NavigationButtons =>
        [OverviewNav, ProcessesNav, ProtectionNav, ApplicationRulesNav, HistoryNav, CustomNav, HealthNav];

    private void InitializeNavigationChrome()
    {
        _navBubbleShowTimer.Tick += (_, _) =>
        {
            _navBubbleShowTimer.Stop();
            if (_navBubbleTarget is { } target) PresentNavBubble(target);
        };
        _navBubbleHideTimer.Tick += (_, _) =>
        {
            _navBubbleHideTimer.Stop();
            HideNavBubble();
        };

        foreach (var button in NavigationButtons)
        {
            button.MouseEnter += (_, _) => RequestNavBubble(button, immediate: false);
            button.MouseLeave += (_, _) => ReleaseNavBubble(button);
            button.GotKeyboardFocus += (_, _) =>
            {
                if (InputModality.GetIsKeyboardMode(this)) RequestNavBubble(button, immediate: true);
            };
            button.LostKeyboardFocus += (_, _) => ReleaseNavBubble(button);
            button.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) HideNavBubble();
            };
        }

        SidebarVersionText.Text = "v" + AppVersion.Current;
        // Saved size, or a default derived from the screen (see MainWindow.WindowSize.cs).
        InitializeWindowSize();
        FullShell.SizeChanged += (_, e) =>
        {
            RefreshNavigationOverlay();
            if (e.WidthChanged) FollowWindowWidth(e.NewSize.Width);
        };
        FullShell.IsVisibleChanged += (_, _) => RefreshNavigationOverlay();
        // Keeps the highlight glued to the active entry while the sidebar width animates.
        Sidebar.SizeChanged += (_, _) => UpdateNavSelectionIndicator(animate: false);
        Loaded += (_, _) => RefreshNavigationOverlay();
        Deactivated += (_, _) => HideNavBubble();
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.B || Keyboard.Modifiers != ModifierKeys.Control || !FullShell.IsVisible) return;
            if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
            e.Handled = true;
            await ToggleSidebarAsync();
        };

        // The strategy row only mirrors these controls, so it listens to them instead of to
        // every code path that can change the underlying settings.
        OverviewBenefitLearningCheckBox.Checked += (_, _) => UpdateStrategyOptionsSummary();
        OverviewBenefitLearningCheckBox.Unchecked += (_, _) => UpdateStrategyOptionsSummary();
        IgnoreMemoryPressureThresholdCheckBox.Checked += (_, _) => UpdateStrategyOptionsSummary();
        IgnoreMemoryPressureThresholdCheckBox.Unchecked += (_, _) => UpdateStrategyOptionsSummary();
        OverviewStableStateSuppressionModeBox.SelectionChanged += (_, _) => UpdateStrategyOptionsSummary();
        PopMotion.RegisterContextMenus();
        InitializeAccountMenu();
        InitializeSettingsOverlay();
        ApplySavedSidebarState();
    }

    private void StrategyOptionsButton_OnClick(object sender, RoutedEventArgs e)
    {
        // Mouse presses are handled by the managed-popup trigger; this is the keyboard path.
        if (ConsumeSuppressedPopupTriggerClick(sender)) return;
        var open = !StrategyOptionsPopup.IsOpen;
        CloseManagedPopups(StrategyOptionsPopup);
        StrategyOptionsPopup.IsOpen = open;
    }

    private void UpdateStrategyOptionsSummary()
    {
        var learning = OverviewBenefitLearningCheckBox.IsChecked == true;
        var parts = new List<string> { T(learning ? "StrategySummaryLearningOn" : "StrategySummaryLearningOff") };
        if (IgnoreMemoryPressureThresholdCheckBox.IsChecked == true) parts.Add(T("StrategySummaryIgnorePressure"));
        // Steady-state suppression depends on learning, so its mode is noise while learning is off.
        if (learning && OverviewStableStateSuppressionModeBox.SelectedItem is StableSuppressionChoice stable)
            parts.Add(TF("StrategySummaryStableFormat", stable.Name));
        var summary = string.Join(" · ", parts);
        StrategyOptionsSummaryText.Text = summary;
        StrategyOptionsButton.ToolTip = summary;
    }

    private void RefreshNavigationOverlay()
    {
        HideNavBubble();
        _ = Dispatcher.BeginInvoke(() => UpdateNavSelectionIndicator(animate: false), DispatcherPriority.Loaded);
    }

    private async void SidebarToggle_OnClick(object sender, RoutedEventArgs e) => await ToggleSidebarAsync();

    private bool? _pendingSidebarCollapsed;
    private int _sidebarToggleVersion;

    private async Task ToggleSidebarAsync()
    {
        var collapse = !(_pendingSidebarCollapsed ?? _sidebarCollapsed);
        _pendingSidebarCollapsed = collapse;
        var version = ++_sidebarToggleVersion;
        // Saving can fail (read-only folder); the sidebar still follows the click.
        _ = await TryUpdateSettingsAsync(settings => settings.SidebarCollapsed = collapse);
        if (version == _sidebarToggleVersion) _pendingSidebarCollapsed = null;
        SetSidebarCollapsed(collapse, animate: true);
    }

    /// <summary>Applies the saved sidebar state without animation (startup, settings reload).</summary>
    private void ApplySavedSidebarState() =>
        SetSidebarCollapsed(_settings.SidebarCollapsed || _windowWasNarrow == true, animate: false);

    private void FollowWindowWidth(double width)
    {
        var narrow = width < SidebarAutoCollapseWidth;
        if (_windowWasNarrow == narrow) return;
        var first = _windowWasNarrow is null;
        _windowWasNarrow = narrow;
        SetSidebarCollapsed(narrow || _settings.SidebarCollapsed, animate: !first);
    }

    private void SetSidebarCollapsed(bool collapse, bool animate)
    {
        _sidebarCollapsed = collapse;
        HideNavBubble();
        CloseAccountMenu(animate: false);
        var width = collapse ? SidebarCollapsedWidth : SidebarExpandedWidth;
        var opacity = collapse ? 0d : 1d;
        // Collapsed: every icon stays exactly where it is when expanded (muscle memory); the memory
        // meter keeps its percent.
        var fades = new FrameworkElement[] { SidebarMemoryLabel, SidebarMemoryDetail, AccountNameText, AccountChevron };
        // The memory card's last row swaps its text for the report icon, so the card never changes height.
        var shows = new FrameworkElement[] { SidebarHealthIcon };
        SidebarResizeGrip.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        if (animate)
        {
            AnimateOverlay(Sidebar, WidthProperty, width, 220);
            foreach (var element in fades) AnimateOverlay(element, OpacityProperty, opacity, 140);
            foreach (var element in shows) AnimateOverlay(element, OpacityProperty, 1 - opacity, 140);
        }
        else
        {
            SetOverlayValue(Sidebar, WidthProperty, width);
            foreach (var element in fades) SetOverlayValue(element, OpacityProperty, opacity);
            foreach (var element in shows) SetOverlayValue(element, OpacityProperty, 1 - opacity);
        }
        _ = Dispatcher.BeginInvoke(() => UpdateNavSelectionIndicator(animate: false), System.Windows.Threading.DispatcherPriority.Loaded);
        SidebarMemoryPercent.HorizontalAlignment = collapse ? System.Windows.HorizontalAlignment.Center : System.Windows.HorizontalAlignment.Right;
        HealthNav.Padding = collapse ? new Thickness(4, 9, 4, 9) : new Thickness(10, 9, 10, 9);
    }

    private void SidebarResizeGrip_OnDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (_sidebarCollapsed) return;
        Sidebar.BeginAnimation(WidthProperty, null);
        Sidebar.Width = Math.Clamp(Sidebar.ActualWidth + e.HorizontalChange, SidebarMinWidth, SidebarMaxWidth);
    }

    private async void SidebarResizeGrip_OnDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (_sidebarCollapsed) return;
        var width = Math.Round(Sidebar.Width);
        _ = await TryUpdateSettingsAsync(settings => settings.SidebarWidth = width);
    }

    private void RequestNavBubble(FrameworkElement target, bool immediate)
    {
        // Expanded entries already show their names.
        if (!_sidebarCollapsed) return;
        _navBubbleHideTimer.Stop();
        _navBubbleTarget = target;
        // Only the first label waits; while the bubble is up it follows the pointer at once.
        if (_navBubbleVisible || immediate)
        {
            _navBubbleShowTimer.Stop();
            PresentNavBubble(target);
            return;
        }
        _navBubbleShowTimer.Stop();
        _navBubbleShowTimer.Start();
    }

    private void ReleaseNavBubble(FrameworkElement target)
    {
        if (!ReferenceEquals(_navBubbleTarget, target)) return;
        _navBubbleTarget = null;
        _navBubbleShowTimer.Stop();
        _navBubbleHideTimer.Stop();
        _navBubbleHideTimer.Start();
    }

    private void PresentNavBubble(FrameworkElement target)
    {
        var label = AutomationProperties.GetName(target);
        if (string.IsNullOrWhiteSpace(label) || !FullShell.IsVisible || !target.IsVisible || target.ActualHeight <= 0)
        {
            HideNavBubble();
            return;
        }

        var anchor = target.TranslatePoint(new Point(target.ActualWidth, target.ActualHeight / 2), NavigationOverlay);
        var top = Math.Round(anchor.Y - NavBubble.Height / 2);
        Canvas.SetLeft(NavBubble, Math.Round(anchor.X + 10));
        var width = Math.Ceiling(MeasureNavBubbleText(label) + NavBubbleText.Margin.Left + NavBubbleText.Margin.Right);
        NavBubbleText.Text = label;

        if (_navBubbleVisible)
        {
            AnimateOverlay(NavBubble, Canvas.TopProperty, top, 220);
            AnimateOverlay(NavBubble, WidthProperty, width, 220);
        }
        else
        {
            // Nothing to travel from: place it, then fade in with a short slide from the rail.
            SetOverlayValue(NavBubble, Canvas.TopProperty, top);
            SetOverlayValue(NavBubble, WidthProperty, width);
            if (MotionPolicy.Current.IsEnabled)
            {
                NavBubbleOffset.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(-6, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = OverlayEase });
            }
        }
        AnimateOverlay(NavBubble, OpacityProperty, 1, 120);
        _navBubbleVisible = true;
    }

    private void HideNavBubble()
    {
        _navBubbleShowTimer.Stop();
        _navBubbleHideTimer.Stop();
        _navBubbleTarget = null;
        if (!_navBubbleVisible) return;
        _navBubbleVisible = false;
        AnimateOverlay(NavBubble, OpacityProperty, 0, 110);
    }

    private double MeasureNavBubbleText(string text) => new FormattedText(
        text,
        CultureInfo.CurrentUICulture,
        MediaFlowDirection.LeftToRight,
        new Typeface(NavBubbleText.FontFamily, NavBubbleText.FontStyle, NavBubbleText.FontWeight, NavBubbleText.FontStretch),
        NavBubbleText.FontSize,
        System.Windows.Media.Brushes.Black,
        VisualTreeHelper.GetDpi(this).PixelsPerDip).WidthIncludingTrailingWhitespace;

    private void UpdateNavSelectionIndicator(bool animate)
    {
        var selected = NavigationButtons.FirstOrDefault(button => button.IsChecked == true);
        if (selected is null || !FullShell.IsVisible || !selected.IsVisible || selected.ActualHeight <= 0)
        {
            NavSelectionIndicator.Visibility = Visibility.Collapsed;
            _navIndicatorPlaced = false;
            return;
        }

        var origin = selected.TranslatePoint(new Point(0, 0), SidebarHighlightLayer);
        var top = Math.Round(origin.Y);
        Canvas.SetLeft(NavSelectionIndicator, Math.Round(origin.X));
        NavSelectionIndicator.Width = selected.ActualWidth;
        // Height glides with the position: the memory card is taller than an entry, and a jump in
        // height at the start of the slide read as a flash.
        if (animate && _navIndicatorPlaced)
        {
            AnimateOverlay(NavSelectionIndicator, Canvas.TopProperty, top, 220);
            AnimateOverlay(NavSelectionIndicator, HeightProperty, selected.ActualHeight, 220);
        }
        else
        {
            SetOverlayValue(NavSelectionIndicator, Canvas.TopProperty, top);
            SetOverlayValue(NavSelectionIndicator, HeightProperty, selected.ActualHeight);
        }
        NavSelectionIndicator.Visibility = Visibility.Visible;
        _navIndicatorPlaced = true;
    }

    private static readonly IEasingFunction OverlayEase = CreateOverlayEase();

    private static IEasingFunction CreateOverlayEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static void AnimateOverlay(UIElement element, DependencyProperty property, double to, int milliseconds)
    {
        if (!MotionPolicy.Current.IsEnabled)
        {
            SetOverlayValue(element, property, to);
            return;
        }
        element.BeginAnimation(property, new DoubleAnimation(to, TimeSpan.FromMilliseconds(milliseconds))
        {
            EasingFunction = OverlayEase
        }, HandoffBehavior.SnapshotAndReplace);
    }

    private static void SetOverlayValue(UIElement element, DependencyProperty property, double value)
    {
        element.BeginAnimation(property, null);
        element.SetValue(property, value);
    }

    private static string PageSubtitleResourceKey(string pageName) =>
        PageResourceKey(pageName) is { } key ? "PageSubtitle" + key : "Tagline";

    // A resource reference (not a copied string) so the subtitle follows language changes.
    private void UpdatePageSubtitle() =>
        PageSubtitle.SetResourceReference(TextBlock.TextProperty, PageSubtitleResourceKey(_currentPageName));

    private void OverviewProfileSelector_OnTierCommitted(object? sender, int tier)
    {
        var profile = tier switch
        {
            0 => OptimizationProfile.Lite,
            1 => OptimizationProfile.Turbo,
            _ => OptimizationProfile.Ultimate
        };
        // Route through the profile box so the selector shares its confirmation, persistence and
        // rollback path; a rejected change leaves the selection where it was.
        var choice = OverviewProfileBox.Items.OfType<ProfileChoice>()
            .FirstOrDefault(candidate => candidate.BuiltInProfile == profile);
        if (choice is not null) OverviewProfileBox.SelectedItem = choice;
    }

    private void SynchronizeOverviewProfileSelector(ProfileChoice choice)
    {
        var choices = OverviewProfileBox.Items.OfType<ProfileChoice>().ToArray();
        // Built-in tiers live on the selector; the box stays only as the way into custom profiles.
        OverviewProfileSelector.Visibility = choices.Any(candidate => candidate.BuiltInProfile is not null)
            ? Visibility.Visible
            : Visibility.Collapsed;
        OverviewProfileBox.Visibility = choices.Any(candidate => candidate.CustomProfileId is not null)
            ? Visibility.Visible
            : Visibility.Collapsed;
        var index = choice.BuiltInProfile switch
        {
            OptimizationProfile.Lite => 0,
            OptimizationProfile.Turbo => 1,
            OptimizationProfile.Ultimate => 2,
            _ => -1
        };
        OverviewProfileSelector.SelectedIndex = index;
        // The tray panel mirrors the overview: same selector, same custom-profile fallback.
        CompactProfileSelector.Visibility = OverviewProfileSelector.Visibility;
        CompactProfileBox.Visibility = OverviewProfileBox.Visibility;
        CompactProfileSelector.SelectedIndex = index;
    }

    private void UpdateProfileSummary()
    {
        var settings = _settings.ResolveOptimizationSettings(manual: false);
        var trigger = settings.IgnoreMemoryPressureThreshold
            ? T("ProfileSummaryNoThreshold")
            : TF("ProfileSummaryTriggerFormat", MemoryTriggerPresentation.ToUsagePercent(settings.TriggerAvailablePercent));
        var limit = settings.MaxApplications <= 0
            ? T("ProfileSummaryUnlimited")
            : TF("ProfileSummaryLimitFormat", settings.MaxApplications);
        ProfileSummaryText.Text = $"{trigger} · {limit}";
        UpdateStrategyOptionsSummary();
    }
}
