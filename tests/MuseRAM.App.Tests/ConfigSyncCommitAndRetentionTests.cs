using MuseRAM.Engine.ConfigSync;

namespace MuseRAM.App.Tests;

public sealed class ConfigSyncCommitAndRetentionTests
{
    private static DateTimeOffset Now => new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    // Found on a real machine (2026-12-05): the update check finished while the import preview
    // was open, and committing the earlier-prepared settings cleared LastAutomaticUpdateCheckUtc.
    [Fact]
    public void CommitTakesSynchronizedFieldsOnlyAndKeepsLocalFieldsChangedMeanwhile()
    {
        var prepared = new LocalSettings { LanguageCode = "en", LastAutomaticUpdateCheckUtc = null, StartWithWindows = false };
        var current = new LocalSettings { LanguageCode = "zh-CN", LastAutomaticUpdateCheckUtc = Now, StartWithWindows = true, WindowWidth = 1200 };

        var result = ConfigSettingsTransfer.Commit(current, prepared, _ => { });

        Assert.True(result.Succeeded);
        Assert.Equal("en", result.Settings.LanguageCode);
        Assert.Equal(Now, result.Settings.LastAutomaticUpdateCheckUtc);
        Assert.True(result.Settings.StartWithWindows);
        Assert.Equal(1200, result.Settings.WindowWidth);
    }

    [Fact]
    public void PointerIsWrittenBeforeRealSettingsCommitFailureAndRecoveryDoesNotChangeConfiguration()
    {
        var directory = TempDirectory();
        var settingsPath = Path.Combine(directory, "settings.json");
        var store = new LocalSettingsStore(settingsPath);
        store.Save(new LocalSettings { LanguageCode = "en", AutoOptimization = true, ApplicationProtectionRules = new() });
        var current = store.Load();
        var before = File.ReadAllText(settingsPath);
        var backup = ConfigBackups.Create(directory, ConfigSettingsTransfer.Serialize(current, directory), Now, "import");
        var replacement = current.DeepClone();
        replacement.LanguageCode = "zh-CN";
        var attempts = 0;
        LocalSettingsTransactionResult failed;
        // Windows denies atomic replacement while this existing destination disallows FileShare.Delete.
        using (var locked = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failed = ConfigSettingsTransfer.CommitImport(current, replacement, directory, backup, candidate =>
            {
                attempts++;
                Assert.Equal(backup, ConfigBackups.GetRestorePoint(directory));
                Assert.Equal(before, File.ReadAllText(backup));
                store.Save(candidate);
            });
        }
        Assert.Equal(1, attempts); // No compensating write.
        Assert.False(failed.Succeeded);
        Assert.Same(current, failed.Settings);
        Assert.Equal(before, File.ReadAllText(settingsPath));
        Assert.Equal(before, File.ReadAllText(ConfigBackups.GetRestorePoint(directory)!));

        var recovered = ConfigSettingsTransfer.PrepareRestore(failed.Settings,
            ConfigSettingsTransfer.Parse(File.ReadAllText(backup), directory));
        var restored = ConfigSettingsTransfer.Commit(failed.Settings, recovered, store.Save);
        Assert.True(restored.Succeeded);
        Assert.Equal(before, File.ReadAllText(settingsPath));
        ConfigBackups.ClearRestorePoint(directory);
        Assert.Null(ConfigBackups.GetRestorePoint(directory));
    }

    [Fact]
    public void PointerWriteFailurePreventsAnyAttemptToCommitSettings()
    {
        var directory = TempDirectory();
        var store = new LocalSettingsStore(Path.Combine(directory, "settings.json"));
        store.Save(new LocalSettings());
        var current = store.Load();
        var old = ConfigBackups.Create(directory, "old", Now, "import");
        ConfigBackups.SetRestorePoint(directory, old);
        var backup = ConfigBackups.Create(directory, ConfigSettingsTransfer.Serialize(current, directory), Now.AddMinutes(1), "import");
        var replacement = current.DeepClone();
        replacement.AutoOptimization = true;
        var attempted = false;
        using (var locked = new FileStream(Path.Combine(directory, "backups", "last-import.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => ConfigSettingsTransfer.CommitImport(current, replacement, directory, backup, candidate =>
            {
                attempted = true;
                store.Save(candidate);
            }));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }
        Assert.False(attempted);
        Assert.False(store.Load().AutoOptimization);
        Assert.Equal(old, ConfigBackups.GetRestorePoint(directory));
    }

    [Fact]
    public void SuccessfulCommitUsesPreparedPointerAndPersistsReplacement()
    {
        var directory = TempDirectory();
        var store = new LocalSettingsStore(Path.Combine(directory, "settings.json"));
        store.Save(new LocalSettings());
        var current = store.Load();
        var backup = ConfigBackups.Create(directory, ConfigSettingsTransfer.Serialize(current, directory), Now, "import");
        var replacement = current.DeepClone();
        replacement.LanguageCode = "en";
        var result = ConfigSettingsTransfer.CommitImport(current, replacement, directory, backup, store.Save);
        Assert.True(result.Succeeded);
        Assert.Equal("en", store.Load().LanguageCode);
        Assert.Equal(backup, ConfigBackups.GetRestorePoint(directory));
        Assert.Equal("zh-CN", ConfigSettingsTransfer.Parse(File.ReadAllText(backup), directory).LanguageCode);
    }

    [Fact]
    public void OverfullBackupDirectoryRecoversToTenWithoutDeletingNewBackupOrRecoveryPoint()
    {
        var directory = TempDirectory();
        var existing = SeedBackups(directory, 15);
        ConfigBackups.SetRestorePoint(directory, existing[0]);
        var unrelated = Path.Combine(directory, "backups", "museram-settings-not-a-managed-file.json");
        File.WriteAllText(unrelated, "keep");
        var warnings = new List<string>();
        var created = ConfigBackups.Create(directory, "new", Now.AddDays(-1), "import", (path, error) => warnings.Add(path));
        Assert.Empty(warnings);
        Assert.Equal(10, ConfigBackups.List(directory).Count);
        Assert.True(File.Exists(existing[0]));
        Assert.True(File.Exists(created));
        Assert.Equal("new", File.ReadAllText(created));
        Assert.True(File.Exists(unrelated));
        Assert.False(File.Exists(existing[1]));
        Assert.False(File.Exists(existing[6]));
        Assert.True(File.Exists(existing[7]));
    }

    [Fact]
    public void LockedBackupsLogFailuresWithoutBlockingCreationAndNextCreateRetriesCleanup()
    {
        var directory = TempDirectory();
        var existing = SeedBackups(directory, 12);
        ConfigBackups.SetRestorePoint(directory, existing[0]);
        var locks = existing.Skip(1).Select(path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)).ToList();
        var warnings = new List<string>();
        string created;
        try
        {
            created = ConfigBackups.Create(directory, "new", Now.AddDays(-1), "import", (path, error) =>
            {
                Assert.IsAssignableFrom<IOException>(error);
                warnings.Add(path);
            });
            Assert.Equal(11, warnings.Count);
            Assert.Equal(13, ConfigBackups.List(directory).Count);
            Assert.True(File.Exists(created));
            Assert.True(File.Exists(existing[0]));
        }
        finally { foreach (var locked in locks) locked.Dispose(); }
        ConfigBackups.SetRestorePoint(directory, created);
        var next = ConfigBackups.Create(directory, "next", Now.AddDays(1), "import", (path, error) => warnings.Add(path));
        Assert.Equal(10, ConfigBackups.List(directory).Count);
        Assert.Equal(11, warnings.Count);
        Assert.True(File.Exists(created));
        Assert.True(File.Exists(next));
    }

    private static string[] SeedBackups(string directory, int count)
    {
        var root = Path.Combine(directory, "backups");
        Directory.CreateDirectory(root);
        return Enumerable.Range(0, count).Select(index =>
        {
            var stamp = Now.AddMinutes(index).UtcDateTime.ToString("yyyyMMdd'T'HHmmssfffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            var path = Path.Combine(root, $"museram-settings-{stamp}-{Guid.NewGuid():N}-import.json");
            File.WriteAllText(path, "settings-" + index);
            return path;
        }).ToArray();
    }

    private static string TempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-sync-commit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
