using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Windows.Threading;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using CheckBox = System.Windows.Controls.CheckBox;

namespace MuseRAM.App;

// System-level clean items: one switch each in Settings > Optimization strategy, and the tiles at
// the bottom of the health page. Rules and execution live in Core and the engine.
public partial class MainWindow
{
    private static readonly SystemCleanItems[] SystemCleanDisplayOrder =
    [
        SystemCleanItems.FileCache, SystemCleanItems.CombinePages, SystemCleanItems.LowPriorityStandby, SystemCleanItems.Registry,
        SystemCleanItems.AllStandby, SystemCleanItems.ModifiedPages, SystemCleanItems.ModifiedFileCache
    ];
    private const SystemCleanItems AddsAvailable = SystemCleanItems.FileCache | SystemCleanItems.CombinePages | SystemCleanItems.ModifiedPages;
    private const SystemCleanItems TurnsFree = SystemCleanItems.LowPriorityStandby | SystemCleanItems.AllStandby;
    private readonly Dictionary<SystemCleanItems, CheckBox> _systemCleanToggles = [];
    private readonly Dictionary<SystemCleanItems, SystemCleanTile> _systemCleanTiles = [];
    private SystemCleanTile? _systemCleanToday;
    private SystemCleanStatus[] _systemCleanStatus = [];
    private int _systemCleanVersion;

    private sealed record SystemCleanTile(Border Root, TextBlock Value, TextBlock Last, HealthMiniBars? Bars, Ellipse? Dot, TextBlock State, TextBlock? Hint);

    private void InitializeSystemClean()
    {
        _systemCleanToday = CreateSystemCleanTile("SystemCleanToday", null);
        foreach (var item in SystemCleanDisplayOrder)
        {
            SystemCleanSettingRows.Children.Add(CreateSystemCleanSettingRow(item, last: item == SystemCleanDisplayOrder[^1]));
            _systemCleanTiles[item] = CreateSystemCleanTile($"SystemClean{item}", item);
        }
        InitializeSystemCleanRules();
    }

    /// <summary>Name and one short line; the full rule is the name's hover hint, as in the rows above.</summary>
    private Border CreateSystemCleanSettingRow(SystemCleanItems item, bool last)
    {
        var name = SystemCleanText("SettingTitleStyle", $"SystemClean{item}");
        name.ToolTip = SystemCleanHint(item);
        var title = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        title.Children.Add(name);
        title.Children.Add(SystemCleanBadge(AdviceKey(item), AdviceBrush(item)));
        if (!SystemCleanPolicy.OptimizationAllowed.HasFlag(item)) title.Children.Add(SystemCleanBadge("SystemCleanGlobalOnly", "Warning"));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(title);
        text.Children.Add(SystemCleanText("SettingDescriptionStyle", $"SystemClean{item}Summary"));

        var toggle = new CheckBox { Style = (Style)FindResource("SafetyToggleStyle"), VerticalAlignment = VerticalAlignment.Center };
        toggle.SetResourceReference(AutomationProperties.NameProperty, $"SystemClean{item}");
        toggle.Checked += SystemCleanToggle_OnChanged;
        toggle.Unchecked += SystemCleanToggle_OnChanged;
        toggle.Tag = item;
        Grid.SetColumn(toggle, 1);
        _systemCleanToggles[item] = toggle;

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(text);
        row.Children.Add(toggle);
        return new Border { Style = (Style)FindResource(last ? "SettingLastRowStyle" : "SettingRowStyle"), Child = row };
    }

    // One simple rule for both pages: suggested unless the item writes to disk or costs re-reads.
    private static string AdviceKey(SystemCleanItems item) => SystemCleanPolicy.Costly.HasFlag(item) ? "SystemCleanNotAdvised" : "SystemCleanAdvised";

    private static string AdviceBrush(SystemCleanItems item) => SystemCleanPolicy.Costly.HasFlag(item) ? "Warning" : "Success";

    private Border SystemCleanBadge(string key, string brush)
    {
        var label = SystemCleanText(null, key);
        label.FontSize = 11;
        label.SetResourceReference(TextBlock.ForegroundProperty, $"{brush}Brush");
        var badge = new Border { Style = (Style)FindResource("StatusBadgeStyle"), Margin = new Thickness(8, -2, 0, -2), Padding = new Thickness(7, 2, 7, 2), Child = label };
        badge.SetResourceReference(Border.BackgroundProperty, $"{brush}SoftBrush");
        return badge;
    }

    /// <summary>Same look as the load tiles at the top of the page: name, figure, small bars, one line of state.</summary>
    private SystemCleanTile CreateSystemCleanTile(string nameKey, SystemCleanItems? item)
    {
        var withBars = item is not null;
        var name = SystemCleanText("CaptionStyle", nameKey, TextWrapping.NoWrap);
        name.FontSize = 12;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        var value = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, Text = "--" };
        var last = new TextBlock { FontSize = 12, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 3), TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(last, 1);
        var figures = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        figures.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        figures.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        figures.Children.Add(value);
        figures.Children.Add(last);

        var state = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        state.SetResourceReference(StyleProperty, "CaptionStyle");
        state.FontSize = 12;
        var content = new StackPanel();
        TextBlock? hint = null;
        if (item is { } cleaned)
        {
            // The tile is narrow: English needs a shorter word than the settings row.
            hint = SystemCleanText(null, AdviceKey(cleaned) + "Short", TextWrapping.NoWrap);
            hint.FontSize = 11;
            hint.Margin = new Thickness(8, 0, 0, 0);
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.SetResourceReference(TextBlock.ForegroundProperty, $"{AdviceBrush(cleaned)}Brush");
            DockPanel.SetDock(hint, Dock.Right);
        }
        content.Children.Add(name);
        content.Children.Add(figures);
        HealthMiniBars? bars = null;
        Ellipse? dot = null;
        if (withBars)
        {
            // Values are MB: a run of a few MB must not look like a full one.
            bars = new HealthMiniBars { Height = 24, MinimumScale = 32, Margin = new Thickness(0, 8, 0, 0), Values = new double[SystemCleanPolicy.RecentRuns] };
            bars.SetResourceReference(HealthMiniBars.BarBrushProperty, "AccentBrush");
            bars.SetResourceReference(HealthMiniBars.EmptyBrushProperty, "BorderBrush");
            content.Children.Add(bars);
            dot = new Ellipse { Width = 6, Height = 6, Margin = new Thickness(0, 1, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            var line = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            line.Children.Add(dot);
            line.Children.Add(hint!);
            line.Children.Add(state);
            content.Children.Add(line);
        }
        else
        {
            last.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            state.TextWrapping = TextWrapping.Wrap;
            state.Margin = new Thickness(0, 8, 0, 0);
            content.Children.Add(state);
        }
        var root = new Border { Margin = new Thickness(4), Padding = new Thickness(14, 11, 14, 12), CornerRadius = new CornerRadius(10), Child = content };
        root.SetResourceReference(Border.BackgroundProperty, withBars ? "SurfaceRaisedBrush" : "AccentSoftBrush");
        HealthSystemCleanTiles.Children.Add(root);
        return new(root, value, last, bars, dot, state, hint);
    }

    private static TextBlock SystemCleanText(string? style, string key, TextWrapping wrapping = TextWrapping.Wrap)
    {
        var text = new TextBlock();
        if (style is not null) text.SetResourceReference(StyleProperty, style);
        text.TextWrapping = wrapping;
        text.SetResourceReference(TextBlock.TextProperty, key);
        return text;
    }

    /// <summary>Written when it opens: the rule in it is adjustable.</summary>
    private System.Windows.Controls.ToolTip SystemCleanHint(SystemCleanItems item)
    {
        var text = new TextBlock { Width = 340, TextWrapping = TextWrapping.Wrap };
        var hint = new System.Windows.Controls.ToolTip { Content = text };
        hint.Opened += (_, _) => text.Text = SystemCleanHelp(item);
        return hint;
    }

    /// <summary>What the item does, then when it runs by itself with the current rules.</summary>
    private string SystemCleanHelp(SystemCleanItems item)
    {
        var rules = _settings.SystemCleanRules;
        return $"{T($"SystemClean{item}Help")}\n\n" +
            TF($"SystemClean{item}RuleFormat", $"{rules.Megabytes(item)} MB", SystemCleanDuration(rules.Minutes(item)));
    }

    private string SystemCleanDuration(int minutes) => minutes >= 120 && minutes % 60 == 0 || minutes == 60
        ? TF("SystemCleanHoursFormat", minutes / 60)
        : TF("SystemCleanMinutesFormat", minutes);

    private void SynchronizeSystemCleanControls()
    {
        var wasSyncing = _syncingControls;
        _syncingControls = true;
        try
        {
            foreach (var (item, toggle) in _systemCleanToggles) toggle.IsChecked = _settings.SystemCleanEnabled.HasFlag(item);
        }
        finally { _syncingControls = wasSyncing; }
        if (_systemCleanRulesDirty) SynchronizeSystemCleanRuleMarks();
        else LoadSystemCleanRules();
    }

    private async void SystemCleanToggle_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingControls || sender is not CheckBox { Tag: SystemCleanItems item } toggle) return;
        var enable = toggle.IsChecked == true;
        if (enable && SystemCleanPolicy.Costly.HasFlag(item) &&
            ShowThemedMessage(T($"SystemClean{item}"), T($"SystemClean{item}Confirm"), MessageBoxButton.YesNo,
                MessageBoxImage.Warning, T("SystemCleanTurnOn"), T("Cancel")) != MessageBoxResult.Yes)
        {
            SynchronizeSystemCleanControls();
            return;
        }
        await TryUpdateSettingsAsync(settings =>
            settings.SystemCleanEnabled = enable ? settings.SystemCleanEnabled | item : settings.SystemCleanEnabled & ~item);
        SynchronizeSystemCleanControls();
        if (HealthPage.IsVisible) RefreshSystemCleanStatus();
    }

    private void HealthSystemCleanSettings_OnClick(object sender, RoutedEventArgs e)
    {
        OpenSettings("Optimization");
        _ = Dispatcher.BeginInvoke(SettingsSystemCleanSection.BringIntoView, DispatcherPriority.Loaded);
    }

    /// <summary>Asked for only while the health page is open.</summary>
    private async void RefreshSystemCleanStatus()
    {
        if (_engineClient is null) return;
        var version = ++_systemCleanVersion;
        var status = (await _engineClient.GetSystemCleanAsync()).SystemClean;
        if (version != _systemCleanVersion || status is null || _exitRequested) return;
        _systemCleanStatus = status;
        RenderSystemCleanStatus();
    }

    private void RenderSystemCleanStatus()
    {
        foreach (var status in _systemCleanStatus)
        {
            if (!_systemCleanTiles.TryGetValue(status.Item, out var tile)) continue;
            var off = status.Decision == SystemCleanDecision.Off;
            // Combining has no size beforehand, so its figure is what the last run did.
            var combine = status.Item == SystemCleanItems.CombinePages;
            tile.Value.Text = (combine ? status.LastBytes : status.Current) is { } size ? DisplayFormat.Bytes(size) : "—";
            tile.Value.SetResourceReference(TextBlock.ForegroundProperty, off ? "MutedBrush" : "TextBrush");
            tile.Last.Text = status.LastFailed ? T("SystemCleanFailed")
                : combine || status.LastBytes is not { } last ? string.Empty
                : TF("SystemCleanLastShortFormat", DisplayFormat.Bytes(last));
            tile.Last.SetResourceReference(TextBlock.ForegroundProperty, status.LastFailed ? "DangerBrush" : "SuccessBrush");
            // The newest run is on the right; runs not made yet are empty stubs on the left.
            tile.Bars!.Values = Enumerable.Repeat(0d, Math.Max(0, SystemCleanPolicy.RecentRuns - status.Recent.Length))
                .Concat(status.Recent.Select(bytes => bytes / (1024d * 1024))).ToArray();
            tile.Dot!.SetResourceReference(Shape.FillProperty, status.LastFailed ? "DangerBrush" : off ? "MutedBrush" : "SuccessBrush");
            // Already on as suggested: nothing left to say.
            tile.Hint!.Visibility = off || SystemCleanPolicy.Costly.HasFlag(status.Item) ? Visibility.Visible : Visibility.Collapsed;
            tile.State.Text = SystemCleanStateText(status, DateTimeOffset.Now);
            var hint = new StringBuilder(SystemCleanHelp(status.Item));
            hint.Append("\n\n").Append(SystemCleanCurrentHint(status)).Append(tile.State.Text);
            if (status.LastRunAt is { } at)
                hint.Append('\n').Append(SystemCleanLastText(status)).Append('\n')
                    .Append(TF("SystemCleanLastHelpFormat", at.LocalDateTime, status.DayCount, DisplayFormat.Bytes(status.DayBytes)));
            hint.Append('\n').Append(T("SystemCleanBarsHelp"));
            tile.Root.ToolTip = new System.Windows.Controls.ToolTip { Content = new TextBlock { Text = hint.ToString(), Width = 340, TextWrapping = TextWrapping.Wrap } };
        }
        if (_systemCleanToday is not { } today) return;
        long Total(SystemCleanItems items) => _systemCleanStatus.Where(status => items.HasFlag(status.Item)).Sum(status => status.DayBytes);
        var runs = _systemCleanStatus.Sum(status => status.DayCount);
        today.Value.Text = runs == 0 ? "—" : $"+{DisplayFormat.Bytes(Total(AddsAvailable))}";
        today.Last.Text = runs == 0 ? string.Empty : T("SystemCleanTodayGain");
        today.Last.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        today.State.Text = runs == 0 ? T("SystemCleanTodayNone") : TF("SystemCleanTodayCountFormat", runs, DisplayFormat.Bytes(Total(TurnsFree)));
        today.Root.SetResourceReference(ToolTipProperty, "SystemCleanTodayHelp");
    }

    private string SystemCleanCurrentHint(SystemCleanStatus status) =>
        status.Item == SystemCleanItems.Registry && status.Current is not null ? SystemCleanCurrentText(status) + " · " : string.Empty;

    private string SystemCleanCurrentText(SystemCleanStatus status) =>
        status.Item == SystemCleanItems.CombinePages ? T("SystemCleanKnownAfter")
        : status.Current is not { } bytes ? "--"
        : status.Item == SystemCleanItems.Registry ? TF("SystemCleanOccupiesFormat", DisplayFormat.Bytes(bytes))
        : DisplayFormat.Bytes(bytes);

    private string SystemCleanLastText(SystemCleanStatus status)
    {
        if (status.LastRunAt is null) return "—";
        if (status.LastFailed) return T("SystemCleanFailed");
        if (status.LastBytes is not { } bytes) return T("SystemCleanMeasuring");
        var text = DisplayFormat.Bytes(bytes);
        return status.Item switch
        {
            SystemCleanItems.CombinePages => TF("SystemCleanCombinedFormat", text),
            SystemCleanItems.AllStandby or SystemCleanItems.LowPriorityStandby => TF("SystemCleanToFreeFormat", text),
            SystemCleanItems.ModifiedPages or SystemCleanItems.ModifiedFileCache => TF("SystemCleanWrittenFormat", text),
            _ when status.RetainedBytes is { } retained => TF("SystemCleanReducedRetainedFormat", text, DisplayFormat.Bytes(retained)),
            _ => TF("SystemCleanReducedFormat", text)
        };
    }

    private string SystemCleanStateText(SystemCleanStatus status, DateTimeOffset now)
    {
        var wait = status.CooldownEnd is { } end && end > now
            ? end - now >= TimeSpan.FromHours(2)
                ? TF("SystemCleanHoursFormat", (int)Math.Ceiling((end - now).TotalHours))
                : TF("SystemCleanMinutesFormat", (int)Math.Ceiling((end - now).TotalMinutes))
            : TF("SystemCleanMinutesFormat", 1);
        return status.Decision switch
        {
            SystemCleanDecision.BelowThreshold when SystemCleanPolicy.MinimumBytes(status.Item, _settings.SystemCleanRules) is { } minimum =>
                TF("SystemCleanBelowFormat", DisplayFormat.Bytes(minimum)),
            SystemCleanDecision.BelowThreshold => TF("SystemCleanBelowShareFormat", SystemCleanPolicy.AllStandbyMinimumShare * 100),
            SystemCleanDecision.EnoughFree => TF("SystemCleanEnoughFreeFormat", DisplayFormat.Bytes((long)_settings.SystemCleanRules.AllStandbyFreeBelowMegabytes << 20)),
            SystemCleanDecision.CoolingDown => TF("SystemCleanCoolingFormat", wait),
            SystemCleanDecision.LowYield when status.Item == SystemCleanItems.FileCache => TF("SystemCleanRefilledFormat", wait),
            SystemCleanDecision.LowYield => TF("SystemCleanLowYieldFormat", wait),
            _ => T($"SystemCleanState{status.Decision}")
        };
    }

    private void AppendSystemCleanReport(StringBuilder text)
    {
        if (_systemCleanStatus.Length == 0) return;
        text.AppendLine();
        text.AppendLine($"[{T("SystemClean")}]");
        foreach (var status in _systemCleanStatus)
            text.AppendLine($"- {T($"SystemClean{status.Item}")}: {SystemCleanCurrentText(status)}, {SystemCleanLastText(status)}, {SystemCleanStateText(status, DateTimeOffset.Now)}");
    }
}
