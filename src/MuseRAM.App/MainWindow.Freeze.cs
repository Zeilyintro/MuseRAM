using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MuseRAM.Core;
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
    private readonly ProcessFreezeController _freezes = new(new WindowsProcessSuspender());

    private static string FrozenProcessesFile => Path.Combine(AppDataPaths.RootDirectory, "frozen-processes.json");

    private void InitializeFreeze()
    {
        ResumeFreezesLeftByPreviousRun();
        if (System.Windows.Application.Current is { } application)
            application.SessionEnding += (_, _) => ReportThaw(_freezes.ThawAll(ThawReason.SessionEnding));
    }

    private void UpdateFreezeMenuItems(ProcessRow? row)
    {
        var family = row is null ? null : ResolveCurrentTargetFamily(row) ?? row.Family;
        var frozen = family is not null && _freezes.FindFrozen(family) is not null;
        FreezeSelectedApplicationMenuItem.Tag = row;
        ThawSelectedApplicationMenuItem.Tag = row;
        FreezeSelectedApplicationMenuItem.Visibility =
            row is not null && !frozen ? Visibility.Visible : Visibility.Collapsed;
        ThawSelectedApplicationMenuItem.Visibility = frozen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void FreezeSelectedApplication_OnClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProcessRow row) return;
        var name = row.Name;
        // Check before asking, so a refused program does not get a confirmation first.
        if (!TryResolveFreezeTarget(row, out var family, out var isProtected, out var audio)) return;
        var refusal = _freezes.Check(family, isProtected, audio, out _);
        if (refusal != FreezeRefusal.None)
        {
            ShowFreezeRefusal(name, refusal);
            return;
        }
        if (!_settings.ManualFreezePromptSuppressed && !ShowFreezePrompt(name)) return;
        // The dialog may have been open for a while: take a fresh look.
        if (!TryResolveFreezeTarget(row, out family, out isProtected, out audio)) return;

        // Record before suspending: a crash between the two must still lead to a resume.
        PersistFrozenProcesses(family.Processes
            .Where(process => process.StartTimeFileTimeUtc is not null)
            .Select(process => new FrozenProcessIdentity(process.ProcessId, process.StartTimeFileTimeUtc!.Value)));
        var result = _freezes.Freeze(family, isProtected, audio, DateTimeOffset.UtcNow);
        PersistFrozenProcesses();
        if (!result.Succeeded)
        {
            _diagnosticLog.Info($"Freeze refused: {family.DisplayName} ({family.Key}), {result.Refusal}, pid {result.FailedProcessId}.");
            ShowFreezeRefusal(name, result.Refusal);
            return;
        }
        var frozen = result.Application!;
        _diagnosticLog.Info(
            $"Froze {frozen.DisplayName} ({frozen.FamilyKey}): {frozen.Processes.Count} processes " +
            $"[{string.Join(", ", frozen.Processes.Select(process => process.ProcessId))}], " +
            $"working set before {frozen.WorkingSetBeforeBytes / 1048576d:0} MB.");
        _state.Status = TF("FreezeDoneFormat", name, DisplayFormat.Bytes(frozen.WorkingSetBeforeBytes));
        UpdateProcessRows();
        UpdatePreviewRows();
    }

    private void ThawSelectedApplication_OnClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ProcessRow row) return;
        var family = ResolveCurrentTargetFamily(row) ?? row.Family;
        if (_freezes.FindFrozen(family) is not { } application) return;
        ReportThaw(new[] { _freezes.Thaw(application, ThawReason.User) }.OfType<ThawResult>().ToArray(), announce: true);
    }

    private void ThawAllFromUser() => ReportThaw(_freezes.ThawAll(ThawReason.User), announce: true);

    private void ThawOnForeground(int processId)
    {
        if (_freezes.FrozenApplications.Count == 0) return;
        if (_freezes.ThawProcess(processId, ThawReason.Foreground) is { } result) ReportThaw(new[] { result });
    }

    /// <summary>Each sampling round: thaw families with a new process, forget exited ones.</summary>
    private void ReconcileFreezes()
    {
        if (_freezes.FrozenApplications.Count == 0) return;
        ReportThaw(_freezes.Reconcile(_families));
    }

    private void ShutdownFreeze() => ReportThaw(_freezes.ThawAll(ThawReason.Exit));

    private string FrozenStatusHelp(ProcessFamilySnapshot family) =>
        _freezes.FindFrozen(family) is { } application
            ? TF("ProcessStatusFrozenHelp",
                application.FrozenAt.ToLocalTime().ToString("HH:mm"),
                DisplayFormat.Bytes(application.WorkingSetBeforeBytes))
            : T("ProcessStatusFrozen");

    private bool TryResolveFreezeTarget(
        ProcessRow row,
        out ProcessFamilySnapshot family,
        out bool isProtected,
        out IReadOnlySet<int> audio)
    {
        family = ResolveCurrentTargetFamily(row)!;
        isProtected = false;
        audio = new HashSet<int>();
        if (family is null)
        {
            _state.Status = TF("FreezeRefusedFormat", row.Name, T("FreezeRefusalIdentity"));
            return false;
        }
        var protection = CurrentProtectionRules();
        var context = protection.CreateContext(_families.SelectMany(item => item.Processes).ToArray());
        var unprotected = protection.FilterUnprotectedProcesses(family, context);
        isProtected = unprotected is null || unprotected.Processes.Count < family.Processes.Count;
        var active = AudioSessionProbe.ActiveProcessIds();
        if (active is null) _diagnosticLog.Info("Freeze: audio sessions could not be queried; audio check skipped.");
        audio = active ?? new HashSet<int>();
        return true;
    }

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

    private void ReportThaw(IReadOnlyList<ThawResult> results, bool announce = false)
    {
        if (results.Count == 0) return;
        foreach (var result in results)
        {
            _diagnosticLog.Info(
                $"Thawed {result.Application.DisplayName} ({result.Application.FamilyKey}), reason {result.Reason}, " +
                $"frozen {(DateTimeOffset.UtcNow - result.Application.FrozenAt).TotalMinutes:0.#} min, " +
                $"resume failures {result.ResumeFailures}.");
        }
        PersistFrozenProcesses();
        var shown = results.Where(result => result.Reason != ThawReason.ProcessGone).ToArray();
        if (shown.Length > 0 && (announce || shown.Any(result => result.Reason is ThawReason.Foreground or ThawReason.NewProcess)))
        {
            var failures = shown.Sum(result => result.ResumeFailures);
            var names = string.Join(", ", shown.Select(result => result.Application.DisplayName).Distinct());
            _state.Status = failures > 0
                ? TF("ThawPartialFormat", names, failures)
                : TF("ThawDoneFormat", names);
        }
        if (!_exitRequested)
        {
            UpdateProcessRows();
            UpdatePreviewRows();
        }
    }

    private void PersistFrozenProcesses(IEnumerable<FrozenProcessIdentity>? pending = null)
    {
        try
        {
            var identities = _freezes.FrozenApplications
                .SelectMany(application => application.Processes)
                .Concat(pending ?? Array.Empty<FrozenProcessIdentity>())
                .Distinct()
                .ToArray();
            if (identities.Length == 0)
            {
                if (File.Exists(FrozenProcessesFile)) File.Delete(FrozenProcessesFile);
                return;
            }
            File.WriteAllText(FrozenProcessesFile, JsonSerializer.Serialize(identities));
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to record frozen processes.", exception);
        }
    }

    /// <summary>A crash or kill must not leave a program frozen: resume whatever the last run recorded.</summary>
    private void ResumeFreezesLeftByPreviousRun()
    {
        try
        {
            if (!File.Exists(FrozenProcessesFile)) return;
            var left = JsonSerializer.Deserialize<FrozenProcessIdentity[]>(File.ReadAllText(FrozenProcessesFile)) ??
                       Array.Empty<FrozenProcessIdentity>();
            var suspender = new WindowsProcessSuspender();
            foreach (var process in left)
            {
                // False when the process has exited or the PID now belongs to another process.
                var resumed = suspender.TryResume(process.ProcessId, process.StartTimeFileTimeUtc);
                _diagnosticLog.Info($"Frozen process left by the previous run: pid {process.ProcessId}, resumed={resumed}.");
            }
            File.Delete(FrozenProcessesFile);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to resume processes left frozen by the previous run.", exception);
        }
    }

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
        freeze.Click += (_, _) =>
        {
            confirmed = true;
            if (suppress.IsChecked == true)
                _ = TryUpdateSettings(settings => settings.ManualFreezePromptSuppressed = true);
            dialog.DialogResult = true;
        };
        ApplyDialogTheme(dialog);
        _ = dialog.ShowDialog();
        return confirmed;
    }
}
