using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MuseRAM.Engine.ConfigSync;
using MuseRAM.Core;
using Button = System.Windows.Controls.Button;

namespace MuseRAM.App;

// Export / import / restore of the synchronized settings (2026-12-05). The format, merge and
// backups live in ConfigSync (pure logic, tested there); this file only wires them to the window.
// Nothing here runs unless the user asks: no timers, no cached documents.
public partial class MainWindow
{
    private const string ImportBackupReason = "import";

    private static string ConfigSyncDirectory => AppDataPaths.RootDirectory;

    private static KnownFolderMap CurrentKnownFolders() => new(new Dictionary<string, string>
    {
        ["%USERPROFILE%"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ["%LOCALAPPDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        ["%APPDATA%"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ["%PROGRAMFILES%"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ["%PROGRAMFILES(X86)%"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        ["%WINDIR%"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
    });

    private void AccountMenuExport_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: false);
        ExportConfiguration();
    }

    private void AccountMenuImport_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: false);
        ImportConfiguration();
    }

    private void ConfigExport_OnClick(object sender, RoutedEventArgs e) => ExportConfiguration();
    private void ConfigImport_OnClick(object sender, RoutedEventArgs e) => ImportConfiguration();
    private void ConfigRestore_OnClick(object sender, RoutedEventArgs e) => RestoreConfigurationBeforeImport();

    private void ExportConfiguration()
    {
        var now = DateTimeOffset.UtcNow;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = ConfigFile.SuggestedFileName(DateTimeOffset.Now),
            DefaultExt = ".json",
            Filter = T("ConfigFileFilter") + "|*.json",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var folders = CurrentKnownFolders();
            var snapshot = SyncItems.Capture(_settings, SyncStateStore.Load(ConfigSyncDirectory), now, folders);
            var document = new SyncDocument
            {
                ExportedAtUtc = now,
                DeviceId = snapshot.State.DeviceId,
                DeviceName = Environment.MachineName,
                Items = snapshot.Items
            };
            using (var stream = File.Create(dialog.FileName)) ConfigFile.Write(stream, document);
            var stateSaved = SaveConfigSyncState(snapshot.State);
            var path = dialog.FileName;
            ShowToast(T("ConfigExported"), stateSaved ? Path.GetFileName(path) : T("ConfigStateSaveFailed"), stateSaved ? ToastKind.Success : ToastKind.Warning,
                [new ToastAction(T("OpenFileLocation"), () => RevealInExplorer(path))]);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Unable to export settings.", exception);
            ShowToast(T("ConfigExportFailed"), exception.Message, ToastKind.Error);
        }
    }

    private void ImportConfiguration()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            DefaultExt = ".json",
            Filter = T("ConfigFileFilter") + "|*.json",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };
        if (dialog.ShowDialog(this) != true) return;

        ConfigFileReadResult read;
        try
        {
            using var stream = File.OpenRead(dialog.FileName);
            read = ConfigFile.Read(stream);
        }
        catch (Exception exception)
        {
            ShowToast(T("ConfigImportFailed"), exception.Message, ToastKind.Error);
            return;
        }
        if (read.Status != ConfigFileReadStatus.Success || read.Document is not { } document)
        {
            ShowToast(T("ConfigImportFailed"), T(read.Status switch
            {
                ConfigFileReadStatus.UnsupportedVersion => "ConfigImportTooNew",
                ConfigFileReadStatus.InvalidFormat => "ConfigImportNotMuseRam",
                _ => "ConfigImportCorrupt"
            }), ToastKind.Warning);
            return;
        }

        try
        {
            var now = DateTimeOffset.UtcNow;
            var folders = CurrentKnownFolders();
            var state = SyncStateStore.Load(ConfigSyncDirectory);
            var local = SyncItems.Capture(_settings, state, now, folders);
            var plan = SyncMerge.Plan(local.Items, document.Items, SyncMergeMode.ImportFile);
            if (plan.Status != ConfigFileReadStatus.Success)
            {
                ShowToast(T("ConfigImportFailed"), plan.Error ?? T("ConfigImportCorrupt"), ToastKind.Warning);
                return;
            }
            // Run the real application before confirmation and commit this exact prepared result.
            var applied = SyncMerge.Apply(_settings, plan, folders);
            if (plan.Changes.Count == 0 && plan.SkippedItems.Count == 0 && plan.ConflictItems.Count == 0)
            {
                var saved = SaveConfigSyncState(local.State);
                ShowToast(T("ConfigImportNothing"), saved ? null : T("ConfigStateSaveFailed"), saved ? ToastKind.Info : ToastKind.Warning);
                return;
            }
            if (!ConfirmImport(Path.GetFileName(dialog.FileName), document, plan)) return;
            if (plan.Changes.Count == 0)
            {
                if (!SaveConfigSyncState(local.State)) ShowToast(T("ConfigStateSaveFailed"), kind: ToastKind.Warning);
                return;
            }

            string backupPath;
            try
            {
                backupPath = ConfigBackups.Create(ConfigSyncDirectory, SerializeSettings(_settings), now, ImportBackupReason,
                    (path, error) => _diagnosticLog.Warning($"Unable to retire settings backup: {path}", error));
            }
            catch (Exception exception)
            {
                // Never import without a way back.
                _diagnosticLog.Error("Unable to back up settings before import.", exception);
                ShowToast(T("ConfigImportFailed"), T("ConfigBackupFailed"), ToastKind.Error);
                return;
            }

            // CommitImport writes the recovery pointer first. If persistence fails, that backup
            // represents the configuration still in use; there is no compensating save.
            if (!ReplaceSettings(applied, backupPath)) return;
            var stateSaved = SaveConfigSyncState(local.State.Acknowledge(_settings, plan, now, folders));
            var count = plan.Changes.Select(change => change.Key).Distinct(StringComparer.Ordinal).Count();
            ShowToast(TF("ConfigImportedFormat", count),
                stateSaved ? ImportIssueSummary(plan) : T("ConfigStateSaveFailed"),
                stateSaved ? ToastKind.Success : ToastKind.Warning,
                [new ToastAction(T("ConfigUndo"), () => RestoreConfigurationBeforeImport(backupPath))]);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Unable to import settings.", exception);
            ShowToast(T("ConfigImportFailed"), exception.Message, ToastKind.Error);
        }
    }

    private void RestoreConfigurationBeforeImport(string? backupPath = null)
    {
        try
        {
            var recovery = ConfigBackups.GetRestorePoint(ConfigSyncDirectory);
            // A stale toast must never restore an already consumed or superseded import.
            if (recovery is null || (backupPath is not null && !string.Equals(backupPath, recovery, StringComparison.OrdinalIgnoreCase)))
            {
                ShowToast(T("ConfigRestoreNothing"), kind: ToastKind.Info);
                return;
            }
            var latest = ConfigBackups.List(ConfigSyncDirectory).Single(backup => string.Equals(backup.Path, recovery, StringComparison.OrdinalIgnoreCase));
            var restored = ConfigSettingsTransfer.PrepareRestore(_settings, ParseSettings(File.ReadAllText(latest.Path)));
            var folders = CurrentKnownFolders();
            var now = DateTimeOffset.UtcNow;
            var currentItems = SyncItems.Capture(_settings, new SyncState(), now, folders).Items;
            var restoredItems = SyncItems.Capture(restored, new SyncState().WithItems(currentItems), now, folders).Items;
            if (SyncMerge.Plan(currentItems, restoredItems, SyncMergeMode.ImportFile).Changes.Count == 0)
            {
                // A failed import or a previous pointer-clear failure can leave a no-op point.
                TryClearConfigRestorePoint();
                ShowToast(T("ConfigRestoreNothing"), kind: ToastKind.Info);
                return;
            }
            if (!ConfirmRestore(latest.CreatedAtUtc.ToLocalTime())) return;
            if (!ReplaceSettings(restored)) return;
            TryClearConfigRestorePoint();
            var stateSaved = SaveConfigSyncState(SyncItems.Capture(_settings, SyncStateStore.Load(ConfigSyncDirectory), DateTimeOffset.UtcNow, CurrentKnownFolders()).State);
            ShowToast(T("ConfigRestored"), stateSaved ? null : T("ConfigStateSaveFailed"), stateSaved ? ToastKind.Success : ToastKind.Warning);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Unable to read the settings backup.", exception);
            ShowToast(T("ConfigRestoreFailed"), exception.Message, ToastKind.Error);
            return;
        }
    }

    private void TryClearConfigRestorePoint()
    {
        try { ConfigBackups.ClearRestorePoint(ConfigSyncDirectory); }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Settings were restored, but the recovery pointer could not be cleared. It will be validated on the next restore.", exception);
        }
    }

    /// <summary>Commit first; runtime/UI failures are logged independently of persistence.</summary>
    private bool ReplaceSettings(LocalSettings replacement, string? importBackupPath = null)
    {
        var previous = _settings;
        var result = importBackupPath is null
            ? ConfigSettingsTransfer.Commit(_settings, replacement, _settingsStore.Save)
            : ConfigSettingsTransfer.CommitImport(_settings, replacement, ConfigSyncDirectory, importBackupPath, _settingsStore.Save);
        if (!result.Succeeded)
        {
            _diagnosticLog.Error("Unable to save imported settings.", result.Error!);
            ShowToast(T("ConfigImportFailed"), result.Error!.Message, ToastKind.Error);
            return false;
        }
        _settings = result.Settings;
        _settingsWriteAvailable = true;

        try { ApplyConfigRuntimeChanges(previous, _settings); }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Settings were committed, but runtime changes could not be fully applied.", exception);
        }
        try
        {
            var language = UiLanguageCatalog.FromCode(_settings.LanguageCode);
            if (language != _uiLanguage)
            {
                _uiLanguage = language;
                ApplyLanguage(_uiLanguage);
                PageTitle.Text = T(PageResourceKey(_currentPageName) ?? "AppTitle");
            }
            LoadSettingsIntoControls();
            RefreshApplicationRuleList();
            RefreshProtectedList();
            UpdateTrayMemoryIcon();
            UpdateLongIdleOptimizationStatus(DateTimeOffset.UtcNow);
            UpdateActionCountdowns();
            UpdateProcessRows();
            RequestProcessRefresh();
        }
        catch (Exception exception)
        {
            _diagnosticLog.Error("Settings were committed, but the interface could not be fully refreshed.", exception);
        }
        return true;
    }

    private bool SaveConfigSyncState(SyncState state)
    {
        if (SyncStateStore.Save(ConfigSyncDirectory, state)) return true;
        _diagnosticLog.Warning("Settings were saved, but sync-state.json could not be saved. The next transfer will retry.");
        return false;
    }

    private void ApplyConfigRuntimeChanges(LocalSettings previous, LocalSettings current)
    {
        var changes = ConfigRuntimeChanges.Compute(previous, current);
        var now = DateTimeOffset.UtcNow;
        if (changes.ResetScheduledOptimizationAnchor)
            _scheduledOptimizationAnchor = now;
        if (changes.ResetGlobalReclaimIntervalAnchor)
            _globalReclaimIntervalAnchor = now;
        if (changes.RecomputeGlobalReclaimStartupDelay)
        {
            _globalReclaimStartupDelayEligibilityInitialized = true;
            _globalReclaimStartupDelayCompleted = !current.GlobalReclaimStartupDelayEnabled ||
                WasStartupDelayAlreadyMissed(current.GlobalReclaimStartupDelayMinutes);
        }
        if (changes.ResetLongIdleOptimization)
        {
            _lastSuccessfulOptimizationAt = now;
            _lastLongIdleEvaluationAt = null;
        }
        if (changes.LiftBackgroundMemoryCaps)
            Report(_memoryCaps.LiftAll(MemoryCapLiftReason.Disabled));
    }

    // The settings store owns the JSON format; go through it rather than serializing here.
    private static string SerializeSettings(LocalSettings settings)
        => ConfigSettingsTransfer.Serialize(settings, Path.GetTempPath());

    private static LocalSettings ParseSettings(string json)
        => ConfigSettingsTransfer.Parse(json, Path.GetTempPath());

    private static void RevealInExplorer(string path) =>
        _ = Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    private bool ConfirmImport(string fileName, SyncDocument document, SyncMergePlan plan)
    {
        var dialog = CreateUpdateDialogWindow(T("ConfigImportTitle"));
        var panel = (StackPanel)dialog.Content;
        panel.Children.Add(new TextBlock { Text = fileName, FontSize = 15, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var source = string.IsNullOrWhiteSpace(document.DeviceName)
            ? TF("ConfigImportSourceFormat", document.ExportedAtUtc.ToLocalTime().ToString("g"), document.AppVersion)
            : TF("ConfigImportSourceDeviceFormat", document.DeviceName, document.ExportedAtUtc.ToLocalTime().ToString("g"), document.AppVersion);
        panel.Children.Add(new TextBlock { Text = source, Style = (Style)FindResource("CaptionStyle"), Margin = new Thickness(0, 4, 0, 14), TextWrapping = TextWrapping.Wrap });

        var list = new Border
        {
            Background = (System.Windows.Media.Brush)FindResource("SurfaceRaisedBrush"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 8, 14, 8)
        };
        var rows = new StackPanel();
        foreach (var group in plan.Changes.GroupBy(change => change.Category).OrderBy(group => group.Key))
        {
            var row = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = T("ConfigCategory" + group.Key) });
            var summary = new TextBlock { Text = DescribeChanges(group), Style = (Style)FindResource("CaptionStyle"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(summary, 1);
            row.Children.Add(summary);
            rows.Children.Add(row);
        }
        list.Child = rows;
        panel.Children.Add(list);
        var issues = ImportIssueSummary(plan);
        if (issues is not null)
            panel.Children.Add(new TextBlock { Text = issues, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) });
        foreach (var issue in plan.SkippedItems)
            panel.Children.Add(new TextBlock { Text = T("ConfigSkippedEntry") + " " + issue.Key, TextWrapping = TextWrapping.Wrap });
        foreach (var issue in plan.ConflictItems)
            panel.Children.Add(new TextBlock { Text = T("ConfigConflictEntry") + " " + issue.Key, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = T("ConfigImportBackupNote"), Style = (Style)FindResource("CaptionStyle"), Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap });

        var confirmed = false;
        var buttons = CreateUpdateDialogButtons();
        AddUpdateDialogButton(buttons, T("ConfigImportButtonConfirm"), true, () => { confirmed = true; dialog.Close(); });
        AddUpdateDialogButton(buttons, T("Cancel"), false, () => dialog.Close());
        panel.Children.Add(buttons);
        ApplyDialogTheme(dialog);
        _ = dialog.ShowDialog();
        return confirmed;
    }

    private string? ImportIssueSummary(SyncMergePlan plan)
    {
        var parts = new List<string>();
        if (plan.SkippedItems.Count > 0) parts.Add(TF("ConfigCannotImportFormat", plan.SkippedItems.Select(item => item.Key).Distinct().Count()));
        if (plan.ConflictItems.Count > 0) parts.Add(TF("ConfigConflictFormat", plan.ConflictItems.Select(item => item.Key).Distinct().Count()));
        return parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    private string DescribeChanges(IEnumerable<SyncChange> changes)
    {
        var parts = new List<string>();
        var added = changes.Count(change => change.Kind == SyncChangeKind.Added);
        var modified = changes.Count(change => change.Kind == SyncChangeKind.Modified);
        var deleted = changes.Count(change => change.Kind == SyncChangeKind.Deleted);
        if (added > 0) parts.Add(TF("ConfigChangeAddedFormat", added));
        if (modified > 0) parts.Add(TF("ConfigChangeModifiedFormat", modified));
        if (deleted > 0) parts.Add(TF("ConfigChangeDeletedFormat", deleted));
        return string.Join(T("ConfigChangeSeparator"), parts);
    }

    private bool ConfirmRestore(DateTimeOffset backupTime)
    {
        var dialog = CreateUpdateDialogWindow(T("ConfigRestoreTitle"));
        var panel = (StackPanel)dialog.Content;
        panel.Children.Add(new TextBlock { Text = TF("ConfigRestoreMessageFormat", backupTime.ToString("g")), TextWrapping = TextWrapping.Wrap, FontSize = 15 });
        var confirmed = false;
        var buttons = CreateUpdateDialogButtons();
        AddUpdateDialogButton(buttons, T("ConfigRestoreButtonConfirm"), true, () => { confirmed = true; dialog.Close(); });
        AddUpdateDialogButton(buttons, T("Cancel"), false, () => dialog.Close());
        panel.Children.Add(buttons);
        ApplyDialogTheme(dialog);
        _ = dialog.ShowDialog();
        return confirmed;
    }
}
