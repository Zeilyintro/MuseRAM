using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Engine.ConfigSync;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class ConfigSyncTests
{
    private static DateTimeOffset Now => new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static KnownFolderMap Folders(string user = "A") => new(new Dictionary<string, string>
    {
        ["%USERPROFILE%"] = $@"C:\Users\{user}",
        ["%LOCALAPPDATA%"] = $@"C:\Users\{user}\AppData\Local",
        ["%APPDATA%"] = $@"C:\Users\{user}\AppData\Roaming",
        ["%PROGRAMFILES%"] = @"C:\Program Files",
        ["%PROGRAMFILES(X86)%"] = @"C:\Program Files (x86)",
        ["%WINDIR%"] = @"C:\Windows"
    });

    [Fact]
    public void EveryPublicWritableSettingsPropertyIsExplicitlyClassifiedExactlyOnce()
    {
        var actual = typeof(LocalSettings).GetProperties().Where(property => property.SetMethod?.IsPublic == true)
            .Select(property => property.Name).Order().ToArray();
        var catalog = SyncCatalog.Fields;
        Assert.Equal(actual, catalog.Select(field => field.PropertyName).Order().ToArray());
        Assert.Equal(catalog.Count, catalog.Select(field => field.PropertyName).Distinct().Count());
        Assert.Equal(39, catalog.Count(field => field.IsSynced));
        Assert.Equal(SyncCategory.General, catalog.Single(field => field.PropertyName == nameof(LocalSettings.KeepInterfaceProcessWhenClosed)).Category);
        Assert.Null(catalog.Single(field => field.PropertyName == nameof(LocalSettings.ProtectedPaths)).Category);
        Assert.Equal(SyncCategory.MemoryCap, catalog.Single(field => field.PropertyName == nameof(LocalSettings.BackgroundMemoryCapEnabled)).Category);
    }

    [Fact]
    public void CaptureWriteReadImportApplyRoundTripsEverySyncedFieldAndPreservesEveryLocalField()
    {
        var source = Sample();
        var target = new LocalSettings
        {
            SettingsVersion = 3, StartWithWindows = true, SidebarCollapsed = false, SidebarWidth = 260,
            WindowWidth = 920, WindowHeight = 690, BenefitLearningSort = "Name",
            DiagnosticDataCollectionEnabled = true, RuntimeProgressPersistenceEnabled = true,
            ManualFreezePromptSuppressed = true, UltimateRiskPromptSuppressed = true,
            SelectedApplicationOptimizationPromptSuppressed = true, ReboundProtectionWarningSuppressed = true,
            UpdateFeedUrl = "https://example.invalid/feed", UpdateDirectory = "target-only",
            UpdateCheckFrequency = UpdateCheckFrequency.EveryStartup, LastAutomaticUpdateCheckUtc = Now,
            SuppressedUpdateVersion = "target", FirstBootStableReviewBootUtcTicks = 123,
            FirstBootStableReviewLaunches = new() { "target" }, HealthAcknowledgedIds = new() { "ack" }, HealthSeenIds = new() { "seen" }
        };
        var before = JsonSerializer.Serialize(target);
        var snapshot = SyncItems.Capture(source, new SyncState(), Now, Folders());
        using var stream = new MemoryStream();
        ConfigFile.Write(stream, Document(snapshot.Items));
        var json = Encoding.UTF8.GetString(stream.ToArray());
        Assert.Contains("\"category\": \"General\"", json);
        Assert.Contains("\"schemaVersion\": 1", json);
        Assert.DoesNotContain("setting:StartWithWindows", json);
        stream.Position = 0;
        var read = ConfigFile.Read(stream);
        Assert.Equal(ConfigFileReadStatus.Success, read.Status);
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), read.Document!.Items, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(target, plan, Folders());
        Assert.Empty(plan.SkippedItems);
        Assert.Equal(before, JsonSerializer.Serialize(target));
        Assert.NotSame(target, applied);
        AssertItemsEqual(snapshot.Items, SyncItems.Capture(applied, new SyncState(), Now, Folders()).Items);
        foreach (var field in SyncCatalog.Fields.Where(field => !field.IsSynced && field.PropertyName != nameof(LocalSettings.ProtectedPaths)))
        {
            var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
            Assert.Equal(JsonSerializer.Serialize(property.GetValue(target)), JsonSerializer.Serialize(property.GetValue(applied)));
        }
        Assert.NotSame(target.HealthSeenIds, applied.HealthSeenIds);
    }

    [Fact]
    public void CaptureKeepsUnchangedTimesAndAuthorsAndMarksOnlyChangedItems()
    {
        var settings = Sample();
        var first = SyncItems.Capture(settings, new SyncState(), Now, Folders());
        var before = JsonSerializer.Serialize(first.State);
        settings.LanguageCode = "zh-CN";
        settings.StartWithWindows = true;
        var second = SyncItems.Capture(settings, first.State, Now.AddMinutes(1), Folders());
        Assert.Equal(before, JsonSerializer.Serialize(first.State));
        Assert.Single(second.Items.Where(item => item.ModifiedUtc == Now.AddMinutes(1)));
        Assert.Equal("setting:LanguageCode", second.Items.Single(item => item.ModifiedUtc == Now.AddMinutes(1)).Key);
        Assert.Equal(first.State.DeviceId, second.State.DeviceId);
        Assert.Equal(first.Items.Count, second.Items.Count);
    }

    [Fact]
    public void AutomaticMergeRetainsIndependentEditsAndIsSymmetric()
    {
        var initial = new LocalSettings();
        var a = SyncItems.Capture(initial, new SyncState { DeviceId = "a" }, Now, Folders());
        var bState = new SyncState { DeviceId = "b" }.WithItems(a.Items);
        var aSettings = initial.DeepClone();
        aSettings.LanguageCode = "en";
        var bSettings = initial.DeepClone();
        bSettings.LightTheme = false;
        var aEdit = SyncItems.Capture(aSettings, a.State, Now.AddMinutes(1), Folders());
        var bEdit = SyncItems.Capture(bSettings, bState, Now.AddMinutes(2), Folders());
        var ab = SyncMerge.Plan(aEdit.Items, bEdit.Items, SyncMergeMode.Automatic);
        var ba = SyncMerge.Plan(bEdit.Items, aEdit.Items, SyncMergeMode.Automatic);
        Assert.Equal(JsonSerializer.Serialize(ab.Items), JsonSerializer.Serialize(ba.Items));
        var applied = SyncMerge.Apply(initial, ab, Folders());
        Assert.Equal("en", applied.LanguageCode);
        Assert.False(applied.LightTheme);
        Assert.Equal(2, ab.Changes.Count);
        Assert.Equal(SyncChangeKind.Modified, ab.Changes[0].Kind);
    }

    [Fact]
    public void NewerTimestampWinsAndEqualTimestampUsesOrdinalDeviceId()
    {
        var old = Item("setting:LightTheme", true, "z", Now);
        var newer = Item("setting:LightTheme", false, "a", Now.AddSeconds(1));
        Assert.False(Assert.Single(SyncMerge.Plan(new[] { old }, new[] { newer }, SyncMergeMode.Automatic).Items).Value!.Value.GetBoolean());
        var tie = newer with { ModifiedUtc = Now };
        var ab = SyncMerge.Plan(new[] { old }, new[] { tie }, SyncMergeMode.Automatic);
        var ba = SyncMerge.Plan(new[] { tie }, new[] { old }, SyncMergeMode.Automatic);
        Assert.Equal("z", Assert.Single(ab.Items).DeviceId);
        Assert.Equal(JsonSerializer.Serialize(ab.Items), JsonSerializer.Serialize(ba.Items));
    }

    [Fact]
    public void DuplicateSameAuthorAndTimeConflictsStillConverge()
    {
        var a = Item("setting:LightTheme", true);
        var b = Item("setting:LightTheme", false);
        Assert.Equal(JsonSerializer.Serialize(SyncMerge.Plan(new[] { a, b }, new[] { b }, SyncMergeMode.Automatic).Items),
            JsonSerializer.Serialize(SyncMerge.Plan(new[] { b, a }, new[] { a }, SyncMergeMode.Automatic).Items));
    }

    [Fact]
    public void TombstoneDeletesOlderEntryAndLaterEditRestoresIt()
    {
        var source = Sample();
        var first = SyncItems.Capture(source, new SyncState(), Now, Folders());
        var id = source.CustomProfiles[0].Id;
        source.CustomProfiles.Clear();
        var deleted = SyncItems.Capture(source, first.State, Now.AddMinutes(1), Folders());
        var tombstone = deleted.Items.Single(item => item.Key == "customProfile:" + id);
        Assert.True(tombstone.Deleted);
        Assert.Null(tombstone.Value);
        var plan = SyncMerge.Plan(first.Items, deleted.Items, SyncMergeMode.Automatic);
        Assert.Contains(plan.Changes, change => change.Key == tombstone.Key && change.Kind == SyncChangeKind.Deleted);
        Assert.Empty(SyncMerge.Apply(Sample(), plan, Folders()).CustomProfiles);
        var restored = first.Items.Single(item => item.Key == tombstone.Key) with { ModifiedUtc = Now.AddMinutes(2) };
        var restore = SyncMerge.Plan(deleted.Items, new[] { restored }, SyncMergeMode.Automatic);
        Assert.Single(SyncMerge.Apply(source, restore, Folders()).CustomProfiles);
        Assert.Contains(restore.Changes, change => change.Key == tombstone.Key && change.Kind == SyncChangeKind.Added);
    }

    [Fact]
    public void TombstonesAreNotRefreshedAndExpireOnlyAfterNinetyDays()
    {
        var settings = Sample();
        var first = SyncItems.Capture(settings, new SyncState(), Now, Folders());
        settings.CustomProfiles.Clear();
        var removed = SyncItems.Capture(settings, first.State, Now, Folders());
        var boundary = SyncItems.Capture(settings, removed.State, Now.AddDays(90), Folders());
        Assert.Contains(boundary.Items, item => item.Deleted && item.ModifiedUtc == Now);
        var expired = SyncItems.Capture(settings, boundary.State, Now.AddDays(90).AddTicks(1), Folders());
        Assert.DoesNotContain(expired.Items, item => item.Deleted);
        Assert.DoesNotContain(expired.State.Items.Values, item => item.Deleted);
        using var stream = new MemoryStream();
        ConfigFile.Write(stream, Document(removed.Items) with { ExportedAtUtc = Now.AddDays(91) });
        stream.Position = 0;
        Assert.DoesNotContain(ConfigFile.Read(stream).Document!.Items, item => item.Deleted);
    }

    [Fact]
    public void ImportOverridesNewerLocalValueAndPreservesEntriesMissingInFile()
    {
        var local = new[] { Item("setting:LightTheme", true, "local", Now.AddDays(1)), Item("setting:LanguageCode", "en") };
        var remote = new[] { Item("setting:LightTheme", false, "remote", Now.AddDays(-1)) };
        var plan = SyncMerge.Plan(local, remote, SyncMergeMode.ImportFile);
        Assert.Equal(2, plan.Items.Count);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, Folders());
        Assert.False(applied.LightTheme);
        Assert.Equal("en", applied.LanguageCode);
        Assert.Equal(2, plan.Changes.Count);
    }

    [Fact]
    public void ImportWithNoLocalSnapshotStillPreservesTargetListEntriesNotInFile()
    {
        var target = Sample();
        var profile = CustomProfilePolicy.Create(OptimizationProfile.Lite, "Second", 1);
        profile.Id = "second";
        var source = new LocalSettings { CustomProfiles = new() { profile } };
        var incoming = SyncItems.Capture(source, new SyncState(), Now, Folders()).Items.Where(item => item.Key == "customProfile:second").ToArray();
        var applied = SyncMerge.Apply(target, SyncMerge.Plan(Array.Empty<SyncItem>(), incoming, SyncMergeMode.ImportFile), Folders());
        Assert.Equal(2, applied.CustomProfiles.Count);
        Assert.Single(target.CustomProfiles);
    }

    [Fact]
    public void PortablePathsExpandAllProtectionAndOptimizationTargetsAndEmbeddedAnchorIdentities()
    {
        var source = Sample();
        var items = SyncItems.Capture(source, new SyncState(), Now, Folders()).Items;
        Assert.Contains(items, item => item.Key == @"protectionRule:%localappdata%\x\x.exe");
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), items, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, Folders("B"));
        Assert.Empty(plan.SkippedItems);
        var protection = applied.ApplicationProtectionRules!.Single(rule => rule.ApplicationExecutablePath.Contains(@"\X\"));
        Assert.Equal(@"C:\Users\B\AppData\Local\X\x.exe", protection.ApplicationExecutablePath);
        Assert.Contains(@"C:\Users\B\AppData\Local\X\child.exe", protection.ProtectedExecutablePaths);
        Assert.Contains(@"C:\Users\B\AppData\Local\X\child.exe", applied.ProtectedPaths);
        var targets = Assert.Single(applied.ApplicationOptimizationRules!).Targets;
        Assert.Equal(@"C:\Users\B\AppData\Roaming\Y\y.exe", targets[0].Path);
        Assert.Contains(@"C:\Users\B\tools\child.exe", targets[0].ExecutablePaths);
        Assert.Equal(@"D:\Portable\z.exe", targets[1].Path);
        var anchor = Assert.Single(applied.StableAnchorSettings);
        Assert.Equal(@"directory:C:\Users\B\AppData\Local\X", anchor.FamilyKey);
        Assert.Contains(@"|component:C:\Users\B\AppData\Local\x\x.exe", anchor.ScopeKey);
        AssertItemsEqual(items, SyncItems.Capture(applied, new SyncState(), Now, Folders("B")).Items);
    }

    [Theory]
    [InlineData(@"c:\users\a\APPDATA\LOCAL\X\x.exe", @"%LOCALAPPDATA%\X\x.exe")]
    [InlineData(@"C:\Users\Aardvark\x.exe", @"C:\Users\Aardvark\x.exe")]
    [InlineData(@"D:\Portable\x.exe", @"D:\Portable\x.exe")]
    [InlineData(@"C:\Program Files (x86)\X\x.exe", @"%PROGRAMFILES(X86)%\X\x.exe")]
    [InlineData(@"C:\Windows\X\x.exe", @"%WINDIR%\X\x.exe")]
    public void FolderReplacementUsesLongestCaseInsensitiveBoundaryMatch(string input, string expected)
    {
        Assert.Equal(expected, Folders().ToPortable(input));
    }

    [Theory]
    [InlineData("{\"format\":\"other\",\"schemaVersion\":1,\"items\":[]}", ConfigFileReadStatus.InvalidFormat)]
    [InlineData("{\"format\":\"museram-config\",\"schemaVersion\":2,\"items\":[]}", ConfigFileReadStatus.UnsupportedVersion)]
    [InlineData("{broken", ConfigFileReadStatus.Corrupt)]
    [InlineData("{\"format\":\"museram-config\",\"schemaVersion\":1,\"items\":null}", ConfigFileReadStatus.Corrupt)]
    [InlineData("{\"format\":\"museram-config\",\"schemaVersion\":1,\"items\":[{\"key\":\"setting:LightTheme\",\"modifiedUtc\":42}]}", ConfigFileReadStatus.Corrupt)]
    public void InvalidDocumentsReturnTypedFailureWithoutMutatingSettings(string json, ConfigFileReadStatus expected)
    {
        var settings = Sample();
        var before = JsonSerializer.Serialize(settings);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var result = ConfigFile.Read(stream);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Document);
        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void DocumentMergeRejectsFutureSchemaWithoutPartialApplication()
    {
        var settings = Sample();
        var before = JsonSerializer.Serialize(settings);
        var remote = Document(new[] { Item("setting:LightTheme", false) }) with { SchemaVersion = 100 };
        var plan = SyncMerge.Plan(Document(Array.Empty<SyncItem>()), remote, SyncMergeMode.ImportFile);
        Assert.Equal(ConfigFileReadStatus.UnsupportedVersion, plan.Status);
        Assert.Empty(plan.Items);
        Assert.Empty(plan.Changes);
        Assert.Equal(before, JsonSerializer.Serialize(SyncMerge.Apply(settings, plan, Folders())));
        Assert.Equal(before, JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void UnknownKeysAndJsonFieldsAreIgnoredEvenWithFutureCategoryNames()
    {
        var node = JsonSerializer.SerializeToNode(Document(new[] { Item("setting:LightTheme", false) }), new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!.AsObject();
        node["futureField"] = new JsonObject { ["future"] = true };
        var items = node["items"]!.AsArray();
        items[0]!["futureItemField"] = 123;
        items.Add(new JsonObject { ["key"] = "future:thing", ["category"] = "FutureCategory", ["value"] = new JsonObject() });
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(node.ToJsonString()));
        var read = ConfigFile.Read(stream);
        Assert.Equal(ConfigFileReadStatus.Success, read.Status);
        Assert.Single(read.Document!.Items);
        var unknown = Item("setting:StartWithWindows", true);
        var plan = SyncMerge.Plan(new[] { unknown }, read.Document.Items.Concat(new[] { unknown }).ToArray(), SyncMergeMode.ImportFile);
        Assert.Single(plan.Items);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, Folders());
        Assert.False(applied.StartWithWindows);
        Assert.False(applied.LightTheme);
    }

    [Fact]
    public void MalformedSingleValuesAreSkippedAndExistingEntriesSurvive()
    {
        var target = Sample();
        var incoming = new[]
        {
            Item("setting:LightTheme", new { bad = 1 }),
            Item("setting:LanguageCode", "zh-CN"),
            Item("setting:CustomStableStateSuppression", (object?)null),
            Item("customProfile:profile", new { Id = "wrong-id", Name = "Bad" }),
            Item("optimizationRule:rule", new { Id = "rule", Targets = new object?[] { null } }),
            Item("protectionRule:%localappdata%\\x\\x.exe", new { ApplicationExecutablePath = "%LOCALAPPDATA%\\X\\x.exe", ProtectEntireFamily = false, ProtectedExecutablePaths = Array.Empty<string>() })
        };
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), incoming, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(target, plan, Folders());
        Assert.Equal(5, plan.SkippedItems.Count);
        Assert.Equal(target.LightTheme, applied.LightTheme);
        Assert.Equal("zh-CN", applied.LanguageCode);
        Assert.Equal("My profile", Assert.Single(applied.CustomProfiles).Name);
        Assert.Single(applied.ApplicationOptimizationRules!);
        Assert.Equal(2, applied.ApplicationProtectionRules!.Count);
    }

    [Fact]
    public void MissingFolderTokenIsSkippedRatherThanWrittenAsRelativePath()
    {
        var snapshot = SyncItems.Capture(Sample(), new SyncState(), Now, Folders());
        var incoming = snapshot.Items.Where(item => item.Key.StartsWith("protectionRule:")).ToArray();
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), incoming, SyncMergeMode.ImportFile);
        SyncMerge.Apply(new LocalSettings(), plan, new KnownFolderMap(new Dictionary<string, string>()));
        Assert.Single(plan.SkippedItems);
    }

    [Fact]
    public void LegacyProtectionMirrorIsCapturedAndDeleteRebuildsProtectedPaths()
    {
        var source = new LocalSettings { ProtectedPaths = new() { @"C:\Users\A\AppData\Local\X\x.exe" }, ProtectRelatedProcesses = false };
        var snapshot = SyncItems.Capture(source, new SyncState(), Now, Folders());
        Assert.Null(source.ApplicationProtectionRules);
        var rule = snapshot.Items.Single(item => item.Key.StartsWith("protectionRule:"));
        var applied = SyncMerge.Apply(new LocalSettings(), SyncMerge.Plan(Array.Empty<SyncItem>(), snapshot.Items, SyncMergeMode.ImportFile), Folders("B"));
        Assert.Single(applied.ProtectedPaths);
        Assert.False(applied.ProtectRelatedProcesses);
        var deleted = rule with { Deleted = true, Value = null, ModifiedUtc = Now.AddMinutes(1) };
        var plan = SyncMerge.Plan(new[] { rule }, new[] { deleted }, SyncMergeMode.Automatic);
        var removed = SyncMerge.Apply(applied, plan, Folders("B"));
        Assert.Empty(removed.ProtectedPaths);
        Assert.Empty(removed.ApplicationProtectionRules!);
    }

    [Fact]
    public void AcknowledgingRemoteItemsPreservesRemoteTimestampAndAuthorOnNextCapture()
    {
        var remote = SyncItems.Capture(Sample(), new SyncState { DeviceId = Guid.NewGuid().ToString() }, Now, Folders());
        var localState = new SyncState();
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), remote.Items, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, Folders());
        Assert.Empty(plan.SkippedItems);
        var acknowledged = localState.Acknowledge(applied, plan, Now.AddDays(1), Folders());
        var recaptured = SyncItems.Capture(applied, acknowledged, Now.AddDays(1), Folders());
        Assert.Equal(localState.DeviceId, recaptured.State.DeviceId);
        Assert.Equal(JsonSerializer.Serialize(remote.Items), JsonSerializer.Serialize(recaptured.Items));
    }

    [Fact]
    public void StateRoundTripsDeviceHashesTimesAuthorsAndTombstonesAndCorruptionFallsBack()
    {
        var directory = TempDirectory();
        var settings = Sample();
        var first = SyncItems.Capture(settings, new SyncState(), Now, Folders());
        settings.CustomProfiles.Clear();
        var snapshot = SyncItems.Capture(settings, first.State, Now.AddMinutes(1), Folders());
        Assert.True(SyncStateStore.Save(directory, snapshot.State));
        var loaded = SyncStateStore.Load(directory);
        Assert.Equal(JsonSerializer.Serialize(snapshot.State), JsonSerializer.Serialize(loaded));
        Assert.Single(Directory.GetFiles(directory));
        File.WriteAllText(Path.Combine(directory, "sync-state.json"), "{broken");
        var fallback = SyncStateStore.Load(directory);
        Assert.Empty(fallback.Items);
        Assert.True(Guid.TryParse(fallback.DeviceId, out _));
        File.WriteAllText(Path.Combine(directory, "sync-state.json"), "null");
        Assert.Empty(SyncStateStore.Load(directory).Items);
        Assert.Empty(SyncStateStore.Load(Path.Combine(directory, "missing")).Items);
    }

    [Fact]
    public void StateSaveFailureReturnsFalseWithoutThrowing()
    {
        var directory = TempDirectory();
        var file = Path.Combine(directory, "not-a-directory");
        File.WriteAllText(file, "preserve");
        Assert.False(SyncStateStore.Save(file, new SyncState()));
        Assert.Equal("preserve", File.ReadAllText(file));
        Assert.Empty(SyncStateStore.Load(file).Items);
    }

    [Fact]
    public void BackupsKeepLatestTenAndReadLatestUsesRecordedTime()
    {
        var directory = TempDirectory();
        Assert.Empty(ConfigBackups.List(directory));
        Assert.Null(ConfigBackups.ReadLatest(directory));
        for (var index = 0; index < 13; index++)
        {
            ConfigBackups.Create(directory, "settings-" + index, Now.AddMinutes(index), "before/import");
            Assert.True(ConfigBackups.List(directory).Count <= 10);
        }
        var list = ConfigBackups.List(directory);
        Assert.Equal(10, list.Count);
        Assert.Equal(Now.AddMinutes(12), list[0].CreatedAtUtc);
        Assert.Equal("before_import", list[0].Reason);
        Assert.Equal("settings-12", ConfigBackups.ReadLatest(directory));
        Assert.Equal("settings-3", File.ReadAllText(list[^1].Path));
        var unrelated = Path.Combine(directory, "backups", "user-backup.json");
        File.WriteAllText(unrelated, "preserve");
        ConfigBackups.Create(directory, "settings-13", Now.AddMinutes(13), "undo");
        Assert.Equal("preserve", File.ReadAllText(unrelated));
        Assert.Equal("settings-13", ConfigBackups.ReadLatest(directory));
        Assert.Equal(10, ConfigBackups.List(directory).Count);
    }

    [Fact]
    public void BackupsCreatedAtSameTimeHaveDistinctPaths()
    {
        var directory = TempDirectory();
        var first = ConfigBackups.Create(directory, "first", Now, "test");
        var second = ConfigBackups.Create(directory, "second", Now, "test");
        Assert.NotEqual(first, second);
        Assert.Equal("first", File.ReadAllText(first));
        Assert.Equal("second", File.ReadAllText(second));
        Assert.Equal(2, ConfigBackups.List(directory).Count);
    }

    [Fact]
    public void BackdatedBackupDoesNotDisplaceNewerBackups()
    {
        var directory = TempDirectory();
        for (var index = 0; index < 10; index++) ConfigBackups.Create(directory, "settings-" + index, Now.AddMinutes(index), "test");
        var created = ConfigBackups.Create(directory, "old", Now.AddDays(-1), "backdated");
        Assert.True(File.Exists(created));
        Assert.Equal("old", File.ReadAllText(created));
        Assert.Equal(10, ConfigBackups.List(directory).Count);
        Assert.Equal("settings-9", ConfigBackups.ReadLatest(directory));
        Assert.Equal("old", File.ReadAllText(ConfigBackups.List(directory)[^1].Path));
        Assert.DoesNotContain(ConfigBackups.List(directory), backup => File.ReadAllText(backup.Path) == "settings-0");
    }

    [Fact]
    public void AcknowledgeHashesNormalizedValuesWithoutTurningThemIntoLocalEdits()
    {
        var state = SyncItems.Capture(Sample(), new SyncState(), Now, Folders()).State;
        var incoming = new[] { Item("setting:CandidateDisplayLimit", -1, "remote", Now.AddMinutes(1)),
            Item("setting:LightTheme", new { invalid = true }, "remote", Now.AddMinutes(1)) };
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), incoming, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(Sample(), plan, Folders());
        Assert.Single(plan.SkippedItems);
        var acknowledged = state.Acknowledge(applied, plan, Now.AddMinutes(2), Folders());
        var next = SyncItems.Capture(applied, acknowledged, Now.AddDays(1), Folders());
        var item = next.Items.Single(item => item.Key == "setting:CandidateDisplayLimit");
        Assert.Equal("remote", item.DeviceId);
        Assert.Equal(Now.AddMinutes(1), item.ModifiedUtc);
        Assert.Equal(20, item.Value!.Value.GetInt32());
        Assert.Equal(Now, next.Items.Single(item => item.Key == "setting:LightTheme").ModifiedUtc);
        Assert.Equal(Now, next.Items.Single(item => item.Key == "customProfile:profile").ModifiedUtc);
    }

    [Fact]
    public void ProfileNameCollisionRejectedByNormalizeIsReported()
    {
        var profile = CustomProfilePolicy.Create(OptimizationProfile.Lite, "Lite", 0);
        profile.Id = "collision";
        var incoming = new[] { Item("customProfile:collision", profile) };
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), incoming, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, Folders());
        Assert.Empty(applied.CustomProfiles);
        Assert.Equal("customProfile:collision", Assert.Single(plan.ConflictItems).Key);
    }

    [Fact]
    public void SuggestedFilenameUsesSuppliedDate()
    {
        Assert.Equal("MuseRAM-配置-2026-12-05.json", ConfigFile.SuggestedFileName(Now));
    }

    [Fact]
    public void SyncTypesHoldNoStaticStateAndExposeNoAsyncOrNetworkWork()
    {
        var types = typeof(SyncDocument).Assembly.GetTypes().Where(type => type.Namespace == "MuseRAM.Engine.ConfigSync" && !type.Name.StartsWith('<'));
        Assert.NotEmpty(types);
        foreach (var type in types)
        {
            Assert.Empty(type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).Where(field => !field.IsLiteral));
            Assert.DoesNotContain(type.GetMethods(BindingFlags.Public | BindingFlags.DeclaredOnly | BindingFlags.Static | BindingFlags.Instance),
                method => typeof(Task).IsAssignableFrom(method.ReturnType));
        }
    }

    private static SyncItem Item(string key, object? value, string device = "a", DateTimeOffset? modified = null) => new()
    {
        Key = key, Category = SyncCategory.General, Value = JsonSerializer.SerializeToElement(value), DeviceId = device, ModifiedUtc = modified ?? Now
    };

    private static SyncDocument Document(IReadOnlyList<SyncItem> items) => new()
    {
        Items = items, ExportedAtUtc = Now, DeviceId = "test", DeviceName = "test-machine"
    };

    private static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "museram-config-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void AssertItemsEqual(IReadOnlyList<SyncItem> expected, IReadOnlyList<SyncItem> actual)
    {
        Assert.Equal(expected.Select(item => item.Key), actual.Select(item => item.Key));
        for (var index = 0; index < expected.Count; index++)
            Assert.True(JsonElement.DeepEquals(expected[index].Value!.Value, actual[index].Value!.Value), expected[index].Key);
    }

    private static LocalSettings Sample()
    {
        var custom = CustomProfilePolicy.Create(OptimizationProfile.Ultimate, "My profile", 0);
        custom.Id = "profile";
        var stable = CustomStableStateSuppressionProfilePolicy.Create(OptimizationProfile.Lite, "My stable", 0);
        stable.Id = "stable";
        const string family = @"directory:C:\Users\A\AppData\Local\X";
        var settings = new LocalSettings
        {
            LanguageCode = "en", CloseButtonBehavior = CloseButtonBehavior.MinimizeToTray,
            TrayClickOpensMainWindow = true, ReleaseInterfaceWhenHidden = false, ShowMemoryUsageInTrayIcon = true,
            ColorTheme = "Blue", LightTheme = false, FollowSystemTheme = true,
            Profile = OptimizationProfile.Ultimate, ActiveCustomProfileId = "profile", ShowBuiltInProfiles = false,
            CustomProfiles = new() { custom }, StableStateSuppressionMode = StableStateSuppressionMode.Custom,
            ActiveCustomStableStateSuppressionProfileId = "stable", ShowBuiltInStableStateSuppressionProfiles = false,
            CustomStableStateSuppressionProfiles = new() { stable }, CustomStableStateSuppression = stable.Settings,
            AutoOptimization = true, ScheduledOptimizationEnabled = true, ScheduledOptimizationIntervalMinutes = 120,
            GlobalReclaimIntervalEnabled = true, GlobalReclaimIntervalMinutes = 120,
            GlobalReclaimStartupDelayEnabled = true, GlobalReclaimStartupDelayMinutes = 10,
            LongIdleOptimizationEnabled = true, LongIdleOptimizationMinutes = 90,
            SystemCleanEnabled = SystemCleanItems.AllStandby | SystemCleanItems.Registry,
            SystemCleanRules = new() { FileCacheMegabytes = 300, RegistryMinutes = 120 },
            EnhancedSafety = true, IgnoreMemoryPressureThreshold = true, IntelligentCandidateSelection = true,
            QuickCandidateSelection = true, ProtectRelatedProcesses = false, CandidateDisplayLimit = 40,
            BackgroundMemoryCapEnabled = true,
            ApplicationProtectionRules = new()
            {
                new() { ApplicationExecutablePath = @"C:\Users\A\AppData\Local\X\x.exe", ProtectEntireFamily = false,
                    ProtectedExecutablePaths = new() { @"C:\Users\A\AppData\Local\X\child.exe" } },
                new() { ApplicationExecutablePath = @"D:\Portable\z.exe", ProtectEntireFamily = true }
            },
            ApplicationOptimizationRules = new()
            {
                new() { Id = "rule", Targets = new()
                {
                    new() { TargetType = ApplicationOptimizationTargetType.ExecutableGroup, Path = @"C:\Users\A\AppData\Roaming\Y\y.exe",
                        ExecutablePaths = new() { @"C:\Users\A\tools\child.exe" }, BypassProtectionConfirmed = true },
                    new() { TargetType = ApplicationOptimizationTargetType.Executable, Path = @"D:\Portable\z.exe", BypassProtectionConfirmed = false }
                } }
            },
            StableAnchorSettings = new() { new(family, ApplicationStableScopeIdentity.For(family,
                new[] { family + @"|component:C:\Users\A\AppData\Local\X\x.exe" }), StableAnchorMode.Fixed, 400L * 1024 * 1024) }
        };
        // Normalize the fixture like settings loaded by the application, with no file access.
        var normalized = (LocalSettings)typeof(LocalSettingsStore).GetMethod("Normalize", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { settings })!;
        normalized.ProtectRelatedProcesses = false;
        return normalized;
    }
}
