using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Button = System.Windows.Controls.Button;
using MediaBrush = System.Windows.Media.Brush;

namespace MuseRAM.App;

// Manual freeze (experimental; the right-click confirmation is the opt-in). The user freezes an application from the process
// list; decisions and suspend/resume live in Core (ProcessFreezeController). This part handles the
// menu, the confirmation, thawing on foreground / new process / exit / session end, and makes sure
// nothing stays frozen after MuseRAM is gone: frozen processes are recorded in frozen-processes.json
// before they are suspended and resumed on the next start.
public partial class MainWindow
{
    private void InitializeFreeze()
    {
        ResumeFreezesLeftByPreviousRun();
        if (System.Windows.Application.Current is { } application)
            application.SessionEnding += (_, _) => _ = _engineClient!.SessionEndingAsync();
    }

    private void UpdateFreezeMenuItems(ProcessRow? row)
    {
        var family = row is null ? null : ResolveCurrentTargetFamily(row) ?? row.Family;
        var frozen = family is not null && DisplayState(family).Frozen is not null;
        FreezeSelectedApplicationMenuItem.Tag = row;
        ThawSelectedApplicationMenuItem.Tag = row;
        FreezeSelectedApplicationMenuItem.Visibility =
            row is not null && !frozen ? Visibility.Visible : Visibility.Collapsed;
        ThawSelectedApplicationMenuItem.Visibility = frozen ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void FreezeSelectedApplication_OnClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProcessRow row || _engineClient is null) return;
        var name = row.Name;
        var identity = new EngineApplicationIdentity(row.Family.Key, name, row.Path);
        var check = (await _engineClient.CheckFreezeAsync(identity)).Freeze;
        if (check is null || check.Busy) return;
        if (check.Refusal != FreezeRefusal.None) { ShowFreezeRefusal(name, check.Refusal); return; }
        if (!_settings.ManualFreezePromptSuppressed && !ShowFreezePrompt(name)) return;
        var result = (await _engineClient.FreezeAsync(identity)).Freeze;
        if (result is null || result.Busy) return;
        if (result.Refusal != FreezeRefusal.None) { ShowFreezeRefusal(name, result.Refusal); return; }
        _state.Status = TF("FreezeDoneFormat", name, DisplayFormat.Bytes(result.WorkingSetBeforeBytes));
        RequestProcessRefresh();
    }

    private async void ThawSelectedApplication_OnClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProcessRow row || _engineClient is null) return;
        await _engineClient.ThawAsync(new(row.Family.Key, row.Name, row.Path));
    }

    private async void ThawAllFromUser()
    {
        if (_engineClient is not null) await _engineClient.ThawAllAsync();
    }

    private string FrozenStatusHelp(ProcessFamilySnapshot family) =>
        DisplayState(family).Frozen is { } application
            ? TF("ProcessStatusFrozenHelp",
                application.FrozenAt.ToLocalTime().ToString("HH:mm"),
                DisplayFormat.Bytes(application.WorkingSetBeforeBytes))
            : T("ProcessStatusFrozen");

    private void ShowFreezeRefusal(string name, FreezeRefusal refusal)
    {
        var reason = refusal switch
        {
            FreezeRefusal.AlreadyFrozen => T("FreezeRefusalAlreadyFrozen"),
            FreezeRefusal.Protected => T("FreezeRefusalProtected"),
            FreezeRefusal.Foreground => T("FreezeRefusalForeground"),
            FreezeRefusal.VisibleWindow => T("FreezeRefusalVisibleWindow"),
            FreezeRefusal.MuseRamProcess => T("FreezeRefusalMuseRam"),
            FreezeRefusal.SystemProcess => T("FreezeRefusalSystem"),
            FreezeRefusal.AudioActive => T("FreezeRefusalAudio"),
            FreezeRefusal.SuspendFailed => T("FreezeRefusalSuspendFailed"),
            _ => T("FreezeRefusalIdentity")
        };
        _state.Status = TF("FreezeRefusedFormat", name, reason);
    }

    /// <summary>A crash or kill must not leave a program frozen: resume whatever the last run recorded.</summary>
    private void ResumeFreezesLeftByPreviousRun() => _runtime.ResumeFreezesLeftByPreviousRun();

    private bool ShowFreezePrompt(string applicationName)
    {
        var confirmed = false;
        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("LucideIconPathStyle"),
            Data = (Geometry)FindResource("IconAlertTriangle"),
            Width = 22,
            Height = 22,
            Stroke = (MediaBrush)FindResource("WarningBrush"),
            VerticalAlignment = VerticalAlignment.Top
        };
        var message = new TextBlock
        {
            Text = TF("FreezePromptFormat", applicationName),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            Foreground = (MediaBrush)FindResource("TextBrush")
        };
        var suppress = new System.Windows.Controls.CheckBox
        {
            Content = T("SelectedOptimizationDoNotRemind"),
            Style = (Style)FindResource("ThemedCheckBoxStyle"),
            Margin = new Thickness(0, 16, 0, 0)
        };
        var cancel = new Button
        {
            Content = T("Cancel"),
            MinWidth = 92,
            IsCancel = true,
            IsDefault = true,
            Style = (Style)FindResource("ButtonStyle")
        };
        var freeze = new Button
        {
            Content = T("FreezeConfirm"),
            MinWidth = 108,
            Margin = new Thickness(10, 0, 0, 0),
            Style = (Style)FindResource("PrimaryButtonStyle")
        };
        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 22, 0, 0)
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(freeze);
        var details = new StackPanel();
        details.Children.Add(message);
        details.Children.Add(suppress);
        details.Children.Add(buttons);
        var root = new Grid { Margin = new Thickness(24) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(icon);
        Grid.SetColumn(details, 2);
        root.Children.Add(details);
        var dialog = new Window
        {
            Owner = this,
            Title = T("FreezePromptTitle"),
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = (MediaBrush)FindResource("WindowBrush"),
            Foreground = (MediaBrush)FindResource("TextBrush"),
            Content = root
        };
        freeze.Click += async (_, _) =>
        {
            confirmed = true;
            if (suppress.IsChecked == true)
                _ = await TryUpdateSettingsAsync(settings => settings.ManualFreezePromptSuppressed = true);
            if (dialog.IsVisible) dialog.DialogResult = true;
        };
        ApplyDialogTheme(dialog);
        _ = dialog.ShowDialog();
        return confirmed;
    }
}
