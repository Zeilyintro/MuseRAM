using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MuseRAM.Core;

namespace MuseRAM.App;

// Custom page > System clean: when automatic runs may clean each item. One set for all profiles;
// edits wait for Save, like the other two tabs.
public partial class MainWindow
{
    private sealed record SystemCleanRuleSlider(SystemCleanItems Item, bool IsSize, int Unit, Slider Slider, TextBlock Value);

    private readonly List<SystemCleanRuleSlider> _systemCleanRuleSliders = [];
    private readonly Dictionary<SystemCleanItems, FrameworkElement> _systemCleanRuleOffMarks = [];
    private bool _loadingSystemCleanRules;
    private bool _systemCleanRulesDirty;

    private void InitializeSystemCleanRules()
    {
        foreach (var item in SystemCleanDisplayOrder) SystemCleanRuleTiles.Children.Add(CreateSystemCleanRuleTile(item));
        LoadSystemCleanRules();
    }

    private Border CreateSystemCleanRuleTile(SystemCleanItems item)
    {
        var name = SystemCleanText("SettingTitleStyle", $"SystemClean{item}");
        name.ToolTip = SystemCleanHint(item);
        var off = SystemCleanText("CaptionStyle", "SystemCleanStateOff");
        off.FontSize = 12;
        DockPanel.SetDock(off, Dock.Right);
        _systemCleanRuleOffMarks[item] = off;
        var title = new DockPanel { LastChildFill = false };
        title.Children.Add(off);
        title.Children.Add(name);
        var content = new StackPanel();
        content.Children.Add(title);
        if (SystemCleanRules.MegabytesRange(item) is { } size)
            AddSlider(size, isSize: true, item == SystemCleanItems.AllStandby ? "SystemCleanRuleFreeBelow" : "SystemCleanRuleSize");
        AddSlider(SystemCleanRules.MinutesRange(item), isSize: false,
            item == SystemCleanItems.ModifiedFileCache ? "SystemCleanRuleScheduledInterval" : "SystemCleanRuleInterval");
        var tile = new Border { Margin = new Thickness(6), Padding = new Thickness(16, 14, 16, 12), CornerRadius = new CornerRadius(10), Child = content };
        tile.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
        return tile;

        void AddSlider(SystemCleanRange range, bool isSize, string labelKey)
        {
            // An item that waits hours is easier to set in hours.
            var unit = !isSize && range.Step % 60 == 0 ? 60 : 1;
            var label = SystemCleanText(null, labelKey);
            label.FontSize = 13;
            var value = new TextBlock { Style = (Style)FindResource("SliderValueTextStyle") };
            var line = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            line.Children.Add(label);
            line.Children.Add(value);
            var slider = new Slider
            {
                Style = (Style)FindResource("EditorSliderStyle"),
                Minimum = range.Minimum / unit,
                Maximum = range.Maximum / unit,
                TickFrequency = range.Step / unit,
                IsSnapToTickEnabled = true
            };
            slider.SetResourceReference(AutomationProperties.NameProperty, labelKey);
            SliderDefault.SetValue(slider, range.Default / unit);
            slider.ValueChanged += SystemCleanRuleSlider_OnValueChanged;
            content.Children.Add(line);
            content.Children.Add(slider);
            _systemCleanRuleSliders.Add(new(item, isSize, unit, slider, value));
        }
    }

    private void SystemCleanRuleSlider_OnValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSystemCleanRuleValues();
        if (_loadingSystemCleanRules) return;
        // Moved back to where it was: nothing left to keep or discard.
        SetSystemCleanRulesDirty(ReadSystemCleanRules() != _settings.SystemCleanRules);
    }

    private void UpdateSystemCleanRuleValues()
    {
        foreach (var rule in _systemCleanRuleSliders)
        {
            var value = (int)Math.Round(rule.Slider.Value);
            rule.Value.Text = rule.IsSize ? $"{value} MB" : SystemCleanDuration(value * rule.Unit);
        }
    }

    private SystemCleanRules ReadSystemCleanRules() => _systemCleanRuleSliders.Aggregate(_settings.SystemCleanRules, (rules, rule) =>
    {
        var value = (int)Math.Round(rule.Slider.Value) * rule.Unit;
        return rule.IsSize ? rules.WithMegabytes(rule.Item, value) : rules.WithMinutes(rule.Item, value);
    }).Normalize();

    private void ShowSystemCleanRules(SystemCleanRules rules)
    {
        _loadingSystemCleanRules = true;
        try
        {
            foreach (var rule in _systemCleanRuleSliders)
                rule.Slider.Value = (double)(rule.IsSize ? rules.Megabytes(rule.Item)!.Value : rules.Minutes(rule.Item)) / rule.Unit;
        }
        finally { _loadingSystemCleanRules = false; }
        UpdateSystemCleanRuleValues();
    }

    private void LoadSystemCleanRules()
    {
        ShowSystemCleanRules(_settings.SystemCleanRules);
        SetSystemCleanRulesDirty(false);
        SynchronizeSystemCleanRuleMarks();
    }

    private void SynchronizeSystemCleanRuleMarks()
    {
        foreach (var (item, mark) in _systemCleanRuleOffMarks)
            mark.Visibility = _settings.SystemCleanEnabled.HasFlag(item) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetSystemCleanRulesDirty(bool dirty)
    {
        _systemCleanRulesDirty = dirty;
        SystemCleanRulesDraftBar.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResetSystemCleanRules_OnClick(object sender, RoutedEventArgs e)
    {
        ShowSystemCleanRules(SystemCleanRules.Default);
        SetSystemCleanRulesDirty(ReadSystemCleanRules() != _settings.SystemCleanRules);
    }

    private void DiscardSystemCleanRules_OnClick(object sender, RoutedEventArgs e) => LoadSystemCleanRules();

    private async void SaveSystemCleanRules_OnClick(object sender, RoutedEventArgs e)
    {
        var rules = ReadSystemCleanRules();
        if (!await TryUpdateSettingsAsync(settings => settings.SystemCleanRules = rules)) return;
        LoadSystemCleanRules();
        ShowToast(T("SystemCleanRulesSaved"), kind: ToastKind.Success);
    }
}
