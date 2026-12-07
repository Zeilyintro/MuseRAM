using System.Text.Json;
using MuseRAM.Engine.ConfigSync;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class ConfigSyncTransferTests
{
    private static DateTimeOffset Now => new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static KnownFolderMap Folders(string user = "A") => new(new Dictionary<string, string>
    {
        ["%USERPROFILE%"] = $@"C:\Users\{user}",
        ["%LOCALAPPDATA%"] = $@"C:\Users\{user}\AppData\Local"
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ImportRetainsLocalProfilesAtCapacityOrOnNameCollision(bool stable, bool nameCollision)
    {
        var target = Profiles(stable, nameCollision ? 1 : 8);
        var original = JsonSerializer.Serialize(target);
        var incoming = Profiles(stable, 1, "new", nameCollision ? "Name0" : "Incoming");
        var plan = SyncMerge.Plan(Capture(target), ProfileItems(incoming), SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(target, plan, Folders());
        Assert.Equal(original, JsonSerializer.Serialize(target));
        Assert.Equal(JsonSerializer.Serialize(target.CustomProfiles), JsonSerializer.Serialize(applied.CustomProfiles));
        Assert.Equal(JsonSerializer.Serialize(target.CustomStableStateSuppressionProfiles), JsonSerializer.Serialize(applied.CustomStableStateSuppressionProfiles));
        Assert.Empty(plan.Changes);
        Assert.Empty(plan.SkippedItems);
        Assert.Single(plan.ConflictItems);
        var acknowledged = new SyncState().Acknowledge(applied, plan, Now, Folders());
        Assert.DoesNotContain(acknowledged.Items.Keys, key => key.EndsWith(":new0"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConflictingReplacementKeepsBothLocalEntries(bool stable)
    {
        var target = Profiles(stable, 2);
        var incoming = Profiles(stable, 1, "id", "Name1");
        var plan = SyncMerge.Plan(Capture(target), ProfileItems(incoming), SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(target, plan, Folders());
        Assert.Empty(plan.Changes);
        Assert.Single(plan.ConflictItems);
        Assert.Equal(JsonSerializer.Serialize(target.CustomProfiles), JsonSerializer.Serialize(applied.CustomProfiles));
        Assert.Equal(JsonSerializer.Serialize(target.CustomStableStateSuppressionProfiles), JsonSerializer.Serialize(applied.CustomStableStateSuppressionProfiles));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AutomaticConflictPolicyConvergesAcrossPeers(bool stable, bool nameCollision)
    {
        var a = Profiles(stable, nameCollision ? 1 : 8, "a");
        var b = Profiles(stable, 1, "b", nameCollision ? "Name0" : "New");
        var ab = SyncMerge.Plan(Capture(a), Capture(b), SyncMergeMode.Automatic);
        var ba = SyncMerge.Plan(Capture(b), Capture(a), SyncMergeMode.Automatic);
        var resultA = SyncMerge.Apply(a, ab, Folders());
        var resultB = SyncMerge.Apply(b, ba, Folders());
        Assert.Equal(JsonSerializer.Serialize(Capture(resultA)), JsonSerializer.Serialize(Capture(resultB)));
        Assert.Equal(ab.ConflictItems.Select(item => item.Key), ba.ConflictItems.Select(item => item.Key));
        Assert.Single(ab.ConflictItems);
    }

    [Fact]
    public void DeletingAnEntryFreesCapacityBeforeAddingNewProfile()
    {
        var target = Profiles(false, 8);
        var incoming = ProfileItems(Profiles(false, 1, "new", "Incoming")).ToList();
        incoming.Add(Capture(target).Single(item => item.Key == "customProfile:id7") with { Deleted = true, Value = null });
        var plan = SyncMerge.Plan(Capture(target), incoming, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(target, plan, Folders());
        Assert.Equal(8, applied.CustomProfiles.Count);
        Assert.Contains(applied.CustomProfiles, profile => profile.Id == "new0");
        Assert.Empty(plan.ConflictItems);
        Assert.Contains(plan.Changes, change => change.Key == "customProfile:id7" && change.Kind == SyncChangeKind.Deleted);
    }

    [Fact]
    public void PreviewMatchesActualNormalizedResultWithSeparateConflictsAndInvalidValues()
    {
        var current = Profiles(false, 8);
        var incoming = ProfileItems(Profiles(false, 1, "new", "Incoming")).ToList();
        incoming.Add(Item("setting:LightTheme", new { invalid = true }));
        incoming.Add(Item("setting:LanguageCode", "en"));
        incoming.Add(Item("setting:CandidateDisplayLimit", -1)); // Normalizes to the existing default.
        var plan = SyncMerge.Plan(Capture(current), incoming, SyncMergeMode.ImportFile);
        var previewed = SyncMerge.Apply(current, plan, Folders());
        Assert.Equal("setting:LanguageCode", Assert.Single(plan.Changes).Key);
        Assert.Equal("setting:LightTheme", Assert.Single(plan.SkippedItems).Key);
        Assert.Equal("customProfile:new0", Assert.Single(plan.ConflictItems).Key);
        var changes = JsonSerializer.Serialize(plan.Changes);
        var actual = SyncMerge.Apply(current, plan, Folders());
        Assert.Equal(changes, JsonSerializer.Serialize(plan.Changes));
        Assert.Equal(JsonSerializer.Serialize(previewed), JsonSerializer.Serialize(actual));
    }

    [Fact]
    public void SerializationNeverMutatesSourceEvenWhenSaveNormalizesOrFails()
    {
        var directory = TempDirectory();
        var settings = new LocalSettings { ApplicationProtectionRules = new(), ProtectRelatedProcesses = false, SettingsVersion = 1 };
        var before = JsonSerializer.Serialize(settings);
        var json = ConfigSettingsTransfer.Serialize(settings, directory);
        Assert.Equal(before, JsonSerializer.Serialize(settings));
        Assert.True(JsonSerializer.Deserialize<LocalSettings>(json)!.ProtectRelatedProcesses);
        var blocked = Path.Combine(directory, "blocked");
        File.WriteAllText(blocked, "preserve");
        Assert.ThrowsAny<IOException>(() => ConfigSettingsTransfer.Serialize(settings, blocked));
        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProtectionMirrorAgreesAcrossCaptureApplySaveLoadAndAcknowledgement(bool wholeFamily)
    {
        var directory = TempDirectory();
        var settings = new LocalSettings
        {
            ApplicationProtectionRules = new()
            {
                new() { ApplicationExecutablePath = @"C:\Users\A\X\x.exe", ProtectEntireFamily = wholeFamily,
                    ProtectedExecutablePaths = new() { @"C:\Users\A\X\child.exe" } }
            },
            ProtectRelatedProcesses = !wholeFamily
        };
        var items = Capture(settings);
        Assert.Equal(wholeFamily, items.Single(item => item.Key == "setting:ProtectRelatedProcesses").Value!.Value.GetBoolean());
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), items, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, Folders());
        Assert.Equal(wholeFamily, applied.ProtectRelatedProcesses);
        var store = new LocalSettingsStore(Path.Combine(directory, "settings.json"));
        store.Save(applied);
        var committed = store.Load();
        Assert.Equal(wholeFamily, committed.ProtectRelatedProcesses);
        var acknowledged = new SyncState().Acknowledge(committed, plan, Now, Folders());
        var next = SyncItems.Capture(committed, acknowledged, Now.AddDays(1), Folders());
        Assert.All(next.Items, item => Assert.Equal(Now, item.ModifiedUtc));
    }

    [Fact]
    public void LegacyRestoreUsesBackupProtectionAndRetainsOnlyMachineLocalFields()
    {
        var current = new LocalSettings { ProtectedPaths = new() { @"D:\new.exe" }, StartWithWindows = true, WindowWidth = 1000 };
        var backup = new LocalSettings { ProtectedPaths = new() { @"D:\old.exe" }, ProtectRelatedProcesses = false };
        var restored = ConfigSettingsTransfer.PrepareRestore(current, backup);
        Assert.Equal(@"D:\old.exe", Assert.Single(restored.ProtectedPaths));
        Assert.Equal(@"D:\old.exe", Assert.Single(restored.ApplicationProtectionRules!).ApplicationExecutablePath);
        Assert.False(restored.ProtectRelatedProcesses);
        Assert.True(restored.StartWithWindows);
        Assert.Equal(1000, restored.WindowWidth);
        Assert.Equal(@"D:\new.exe", Assert.Single(current.ProtectedPaths));
        Assert.Null(backup.ApplicationProtectionRules);
    }

    [Fact]
    public void MultiComponentAnchorRoundTripsAcrossMachinesAndMatchesRuntimeScope()
    {
        const string familyA = @"directory:C:\Users\A\AppData\Local\X";
        const string familyB = @"directory:C:\Users\B\AppData\Local\X";
        var scopeA = ApplicationStableScopeIdentity.For(familyA, new[]
        {
            familyA + @"|component:C:\Users\A\AppData\Local\X\a.exe",
            familyA + @"|component:C:\Users\A\AppData\Local\X\b.exe"
        });
        var scopeB = ApplicationStableScopeIdentity.For(familyB, new[]
        {
            familyB + @"|component:C:\Users\B\AppData\Local\X\a.exe",
            familyB + @"|component:C:\Users\B\AppData\Local\X\b.exe"
        });
        var settings = new LocalSettings { StableAnchorSettings = new() { new(familyA, scopeA, StableAnchorMode.Fixed, 400_000_000) } };
        var items = Capture(settings);
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), items, SyncMergeMode.ImportFile);
        var imported = SyncMerge.Apply(new LocalSettings(), plan, Folders("B"));
        var anchor = Assert.Single(imported.StableAnchorSettings);
        Assert.Equal(scopeB, anchor.ScopeKey, ignoreCase: true);
        Assert.DoesNotContain(@"\users\a\", anchor.ScopeKey.ToLowerInvariant());
        var recaptured = SyncItems.Capture(imported, new SyncState { DeviceId = "test" }, Now, Folders("B")).Items;
        Assert.Equal(JsonSerializer.Serialize(items), JsonSerializer.Serialize(recaptured));
    }

    [Fact]
    public void PreparedRestorePointSurvivesRestartAndRotation()
    {
        var directory = TempDirectory();
        var s0 = ConfigBackups.Create(directory, "S0", Now, "import");
        Assert.Null(ConfigBackups.GetRestorePoint(directory));
        ConfigBackups.SetRestorePoint(directory, s0);
        var s1 = ConfigBackups.Create(directory, "S1", Now.AddMinutes(1), "import"); // A backup alone does not advance the pointer.
        Assert.Equal(s0, ConfigBackups.GetRestorePoint(directory));
        Assert.Equal("S0", File.ReadAllText(ConfigBackups.GetRestorePoint(directory)!));
        for (var index = 0; index < 15; index++) ConfigBackups.Create(directory, "failed-import", Now.AddMinutes(index + 2), "import");
        Assert.True(File.Exists(s0));
        Assert.Equal(s0, ConfigBackups.GetRestorePoint(directory));
        Assert.Throws<IOException>(() => ConfigBackups.SetRestorePoint(directory, s1)); // Rotated file cannot become a recovery point.
        Assert.Equal(s0, ConfigBackups.GetRestorePoint(directory));
        var s2 = ConfigBackups.Create(directory, "S2", Now.AddDays(-1), "import");
        ConfigBackups.SetRestorePoint(directory, s2);
        Assert.Equal(s2, ConfigBackups.GetRestorePoint(directory));
        Assert.Equal("S2", File.ReadAllText(s2));
        ConfigBackups.ClearRestorePoint(directory);
        Assert.Null(ConfigBackups.GetRestorePoint(directory));
        Assert.Equal(10, ConfigBackups.List(directory).Count);
    }

    [Fact]
    public void ConfigTransferWiresPreviewCommittedStateBoundUndoAndRuntimeChanges()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MainWindow.ConfigTransfer.cs"));
        // Commit and runtime application moved into the engine's ReplaceSettings command.
        var engine = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EngineHost.SettingsCommands.cs"));
        var preview = source.IndexOf("var applied = SyncMerge.Apply(_settings, plan, folders)", StringComparison.Ordinal);
        var confirmation = source.IndexOf("if (!ConfirmImport(", StringComparison.Ordinal);
        Assert.True(preview >= 0 && preview < confirmation);
        Assert.Contains("Acknowledge(_settings, plan, now, folders)", source);
        Assert.Contains("() => _ = RestoreConfigurationBeforeImportAsync(backupPath)", source);
        Assert.Contains("await _engineClient.ReplaceSettingsAsync(replacement, importBackupPath)", source);
        var replace = engine[engine.IndexOf("internal SettingsCommandResult ReplaceSettings(", StringComparison.Ordinal)..engine.IndexOf("internal LongIdleStatusResult GetLongIdleStatus()", StringComparison.Ordinal)];
        Assert.Contains("ConfigRuntimeChanges.Compute(previous, _settings)", replace);
        Assert.Contains("if (changes.ResetGlobalReclaimIntervalAnchor)", replace);
        Assert.Contains("if (changes.RecomputeGlobalReclaimStartupDelay)", replace);
        Assert.Contains("_scheduledOptimizationAnchor = now", replace);
        Assert.Contains("_globalReclaimIntervalAnchor = now", replace);
        Assert.Contains("WasStartupDelayAlreadyMissed(_settings.GlobalReclaimStartupDelayMinutes, runtime.MuseRamStartedAt)", replace);
        Assert.Contains("_lastSuccessfulOptimizationAt = now", replace);
        Assert.Contains("_lastLongIdleEvaluationAt = null", replace);
        Assert.Contains("_memoryCaps.LiftAll(MemoryCapLiftReason.Disabled)", replace);
        // Runtime changes are applied only after the commit succeeded.
        Assert.True(replace.IndexOf("if (!result.Succeeded)", StringComparison.Ordinal) < replace.IndexOf("ConfigRuntimeChanges.Compute", StringComparison.Ordinal));
        Assert.Contains("UpdateProcessRows();", source);
        // Preview is computed by the engine now; the window requests a fresh process snapshot instead of planning locally.
        Assert.Contains("RequestProcessRefresh();", source);
        // Sync-state IO moved to the engine; a failed save is still reported as a failure, never as success.
        var transfer = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EngineHost.ConfigTransfer.cs"));
        Assert.Contains("var saved = SyncStateStore.Save(directory, state);", transfer);
        Assert.Contains("return new(saved);", transfer);
        Assert.Contains("(await _engineClient!.TransferConfigurationAsync(new(ConfigTransferAction.SaveState, State: state))).Success", source);
        // The sync-state and backup-retire warnings are written where the IO now happens.
        Assert.Contains("_diagnosticLog.Warning(", transfer);
        Assert.DoesNotContain("plan.Changes.Count - plan.SkippedItems.Count", source);
        Assert.DoesNotContain("ReplaceSettings(previous)", source);
        Assert.DoesNotContain("ReplaceSettings(previous)", engine);
        Assert.Contains("ConfigSettingsTransfer.CommitImport(_settings, command.Settings, directory, command.ImportBackupPath, PersistSettings)", replace);
        Assert.Contains("_diagnosticLog.Error(\"Unable to save imported settings.\", result.Error!);", replace);
        Assert.Contains("Settings were committed, but runtime changes could not be fully applied.", replace);
        Assert.Contains("Settings were committed, but the interface could not be fully refreshed.", source);
        var restoreStart = source.IndexOf("private async Task RestoreConfigurationBeforeImportAsync(", StringComparison.Ordinal);
        var restoreEnd = source.IndexOf("private async Task<bool> ReplaceSettingsAsync(", restoreStart, StringComparison.Ordinal);
        Assert.True(restoreStart >= 0 && restoreEnd > restoreStart);
        var restore = source[restoreStart..restoreEnd];
        // A broken restore point is still caught: the window's try wraps the engine query, and a failed
        // engine result is raised as an exception inside it.
        Assert.True(restore.IndexOf("try", StringComparison.Ordinal) < restore.IndexOf("ConfigTransferAction.GetRestorePoint", StringComparison.Ordinal));
        Assert.Contains("if (!result.Success) throw new EngineTransferException(result.Error, result.ErrorType);", source);
        // A stale toast is rejected before anything is prepared; confirmation precedes the commit.
        Assert.True(restore.IndexOf("!string.Equals(backupPath, recovery", StringComparison.Ordinal) < restore.IndexOf("ConfigSettingsTransfer.PrepareRestore", StringComparison.Ordinal));
        Assert.True(restore.IndexOf("ConfigSettingsTransfer.PrepareRestore", StringComparison.Ordinal) < restore.IndexOf("ConfirmRestore(", StringComparison.Ordinal));
        Assert.True(restore.IndexOf("ConfirmRestore(", StringComparison.Ordinal) < restore.IndexOf("await ReplaceSettingsAsync(restored)", StringComparison.Ordinal));
    }

    [Fact]
    public void CorruptRestorePointDoesNotCreateExtraBackupOrAdvanceRecovery()
    {
        var directory = TempDirectory();
        for (var index = 0; index < 10; index++) ConfigBackups.Create(directory, "settings-" + index, Now.AddMinutes(index), "import");
        File.WriteAllText(Path.Combine(directory, "backups", "last-import.json"), "{broken");
        Assert.Throws<JsonException>(() => ConfigBackups.Create(directory, "new", Now, "import"));
        Assert.Equal(10, ConfigBackups.List(directory).Count);
    }

    [Fact]
    public void InvalidRestoreConversionLeavesCurrentConfigurationUntouched()
    {
        var directory = TempDirectory();
        var settings = Profiles(false, 2);
        var before = JsonSerializer.Serialize(settings);
        Assert.Throws<InvalidDataException>(() => ConfigSettingsTransfer.Parse("{broken", directory));
        Assert.Equal(before, JsonSerializer.Serialize(settings));
        Assert.Empty(Directory.GetFiles(directory));
    }

    private static LocalSettings Profiles(bool stable, int count, string idPrefix = "id", string? name = null)
    {
        var settings = new LocalSettings();
        for (var index = 0; index < count; index++)
        {
            if (stable)
            {
                var profile = CustomStableStateSuppressionProfilePolicy.Create(OptimizationProfile.Turbo, name ?? "Name" + index, index);
                profile.Id = idPrefix + index;
                settings.CustomStableStateSuppressionProfiles.Add(profile);
            }
            else
            {
                var profile = CustomProfilePolicy.Create(OptimizationProfile.Turbo, name ?? "Name" + index, index);
                profile.Id = idPrefix + index;
                settings.CustomProfiles.Add(profile);
            }
        }
        return settings;
    }

    private static IReadOnlyList<SyncItem> Capture(LocalSettings settings) => SyncItems.Capture(settings,
        new SyncState { DeviceId = "test" }, Now, Folders()).Items;

    private static IReadOnlyList<SyncItem> ProfileItems(LocalSettings settings) => Capture(settings)
        .Where(item => item.Key.StartsWith("customProfile:") || item.Key.StartsWith("customStableStateSuppressionProfile:")).ToArray();

    private static SyncItem Item(string key, object value) => new()
    {
        Key = key, Category = SyncCategory.Profiles, Value = JsonSerializer.SerializeToElement(value), ModifiedUtc = Now, DeviceId = "test"
    };

    private static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "museram-configsync-review-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
