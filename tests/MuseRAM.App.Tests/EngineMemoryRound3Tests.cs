using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MuseRAM.Core;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

[Collection("Engine allocation")]
public sealed class EngineMemoryRound3Tests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");

    internal static BenefitLearningDocument Learning() => new(6,
        Enumerable.Range(0, 250).Select(i => new ApplicationBenefitLearningRecord(
            "family-" + i, 0.75, 21, 3, Now.AddMinutes(-i))
        {
            ExecutablePath = $@"C:\Program Files\应用 {i}\desktop.exe",
            ComponentKey = "family-" + i + "|component:desktop",
            ValidSampleCount = 21,
            LateWorkingSetSamplesBytes = Enumerable.Range(0, 100).Select(j => 100_000_000L + j).ToArray(),
            StableWorkingSetSamplesBytes = Enumerable.Range(0, 100).Select(j => 200_000_000L + j).ToArray()
        }).ToArray())
    {
        DismissedSuggestionIds = ["sample-id"],
        FamilyStableRecords = Enumerable.Range(0, 112).Select(i => new ApplicationStableLearningRecord(
            "family-" + i, [200_000_000, 210_000_000, 205_000_000], Now, "launch-" + i)
        {
            ComponentKeys = ["family-" + i + "|component:desktop"],
            StableSamples = Enumerable.Range(0, 20).Select(j => new ApplicationStableSample(
                200_000_000 + j, Now.AddSeconds(-j), "launch-" + i, "cycle-1", 1, false)).ToArray()
        }).ToArray()
    };

    internal static LocalSettings Settings() => new()
    {
        FirstBootStableReviewLaunches = Enumerable.Range(0, 300).Select(i =>
            "scope-" + i + "|" + new string('x', 400) + "|launch-" + i).ToList(),
        CustomProfiles = [CustomProfilePolicy.Create(OptimizationProfile.Turbo, "配置 <&> 中文", 0),
            CustomProfilePolicy.Create(OptimizationProfile.Lite, "省内存", 1)],
        CustomStableStateSuppressionProfiles = [CustomStableStateSuppressionProfilePolicy.Create(OptimizationProfile.Turbo, "稳态", 0)],
        ApplicationOptimizationRules = [new() { Id = "rule-1", Targets = [new() {
            TargetType = ApplicationOptimizationTargetType.ExecutableGroup, Path = @"C:\Apps\main.exe",
            ExecutablePaths = [@"C:\Apps\main.exe", @"C:\Apps\child.exe"] }] }],
        ApplicationProtectionRules = [new() { ApplicationExecutablePath = @"C:\Apps\main.exe",
            ProtectedExecutablePaths = [@"C:\Apps\child.exe"], ProtectEntireFamily = false }]
    };

    [Fact]
    public void DocumentsMatchOriginalReflectionBytesAndReadOldFiles()
    {
        var directory = NewDirectory();
        var samples = new object[]
        {
            Learning(), Settings(),
            new ActivityHistoryDocument(1, [ActivityHistoryEntry.Create("key", ["中文", null, 1.25], occurredAt: Now)]),
            new RuntimeProgressDocument(5, Now, 10, 20, null, 30, -40, null, 50,
                [new("family", 1, 2, 30, 40, 5)], [new(1, 2, 3)], []),
            new ReboundHistoryDocument(1, Now, [new(1, OptimizationRunKind.Automatic, Now, null,
                ReboundObservationState.Observing, [new("中文 <&>", 1000, 200)])]),
            new FrozenProcessIdentity[] { new(123, 456) }, new PersistedMemoryCap[] { new(123, 456) }
        };
        foreach (var value in samples)
        {
            var indented = value is not (FrozenProcessIdentity[] or PersistedMemoryCap[]);
            var original = new JsonSerializerOptions { WriteIndented = indented };
            var context = indented ? StorageJsonContext.Indented : StorageJsonContext.Default;
            var type = value.GetType();
            var info = context.GetTypeInfo(type)!;
            var expected = JsonSerializer.SerializeToUtf8Bytes(value, type, original);
            using var stream = new MemoryStream();
            StreamingJson.Write(stream, value, context.Options);
            Assert.Equal(expected, stream.ToArray());
            var old = JsonSerializer.Deserialize(expected, type, original);
            var current = JsonSerializer.Deserialize(expected, info);
            Assert.Equal(JsonSerializer.Serialize(old, type, original), JsonSerializer.Serialize(current, info));
            File.WriteAllBytes(Path.Combine(directory, type.Name + ".json"), expected);
        }
        var learning = new BenefitLearningStore(Path.Combine(directory, nameof(BenefitLearningDocument) + ".json")).LoadWithStatus();
        Assert.Null(learning.ErrorMessage);
        Assert.Equal(250, learning.Records.Count);
        Assert.Equal(112, learning.FamilyStableRecords.Count);
        Assert.Null(new LocalSettingsStore(Path.Combine(directory, nameof(LocalSettings) + ".json")).LoadWithStatus().ErrorMessage);
    }

    [Fact]
    public void ActualStoresMatchOriginalSerializationAfterUnchangedNormalization()
    {
        var directory = NewDirectory();
        var original = new JsonSerializerOptions { WriteIndented = true };
        var data = Learning();
        var learning = new BenefitLearningStore(Path.Combine(directory, "learning.json"));
        learning.Save(data.Records, data.DismissedSuggestionIds, data.FamilyStableRecords);
        object Normalize(string name, object value) => typeof(BenefitLearningStore)
            .GetMethod(name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [value])!;
        var normalized = new BenefitLearningDocument(6,
            (ApplicationBenefitLearningRecord[])Normalize("Normalize", data.Records))
        {
            DismissedSuggestionIds = (string[])Normalize("NormalizeSuggestionIds", data.DismissedSuggestionIds),
            FamilyStableRecords = (ApplicationStableLearningRecord[])Normalize("NormalizeFamilyStableRecords", data.FamilyStableRecords)
        };
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(normalized, original), File.ReadAllBytes(Path.Combine(directory, "learning.json")));
        var settings = Settings();
        var settingsPath = Path.Combine(directory, "settings.json");
        new LocalSettingsStore(settingsPath).Save(settings);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(settings, original), File.ReadAllBytes(settingsPath));
        var runtime = new RuntimeProgressDocument(5, Now, -1, 20, null, 30, -40, null, 50, [], [], []);
        var progressPath = Path.Combine(directory, "runtime.json");
        new RuntimeProgressStore(progressPath).Save(runtime);
        var normalizedProgress = (RuntimeProgressDocument)typeof(RuntimeProgressStore)
            .GetMethod("Normalize", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.Invoke(null, [runtime])!;
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(normalizedProgress, original), File.ReadAllBytes(progressPath));
        var entries = new[] { ActivityHistoryEntry.Create("test", ["中文", 1.25], occurredAt: Now) };
        var historyPath = Path.Combine(directory, "history.json");
        new ActivityHistoryStore(historyPath).Save(entries);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(new ActivityHistoryDocument(1, entries), original), File.ReadAllBytes(historyPath));
        var reboundPath = Path.Combine(directory, "rebound.json");
        new ReboundHistoryStore(reboundPath).Save([], Now);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(new ReboundHistoryDocument(1, Now, []), original), File.ReadAllBytes(reboundPath));
    }

    [Fact]
    public void SyncDocumentsAndStatePreserveOriginalBytesIncludingBom()
    {
        var directory = NewDirectory();
        var original = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
        var snapshot = SyncItems.Capture(Settings(), new SyncState(), Now, new KnownFolderMap(new Dictionary<string, string>()));
        var document = new SyncDocument { ExportedAtUtc = Now, Items = snapshot.Items };
        using var stream = new MemoryStream();
        ConfigFile.Write(stream, document);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(document, original), stream.ToArray());
        Assert.Equal(ConfigFileReadStatus.Success, ConfigFile.Read(new MemoryStream(stream.ToArray())).Status);
        Assert.True(SyncStateStore.Save(directory, snapshot.State));
        Assert.Equal(Encoding.UTF8.Preamble.ToArray().Concat(JsonSerializer.SerializeToUtf8Bytes(snapshot.State, original)),
            File.ReadAllBytes(Path.Combine(directory, "sync-state.json")));
        Assert.Equal(snapshot.State.Items, SyncStateStore.Load(directory).Items);
        var settings = Settings();
        var oldBackup = ConfigBackups.Create(directory, ConfigSettingsTransfer.Serialize(settings, directory), Now, "old-same");
        var currentBackup = ConfigBackups.Create(directory, settings, Now, "current-same");
        Assert.Equal(File.ReadAllBytes(oldBackup), File.ReadAllBytes(currentBackup));
    }

    [Fact]
    public void EveryCalibrationPayloadAndEnvelopeMatchesReflection()
    {
        var types = typeof(StorageJsonContext).GetCustomAttributesData()
            .Where(attribute => attribute.AttributeType == typeof(JsonSerializableAttribute))
            .Select(attribute => (Type)attribute.ConstructorArguments[0].Value!)
            .Where(type => type.Name.EndsWith("CalibrationMetric") || type.Name == "CalibrationMetricEnvelope");
        Assert.Equal(13, types.Count());
        foreach (var type in types)
        {
            var value = Fixture(type);
            var expected = JsonSerializer.SerializeToUtf8Bytes(value, type);
            var info = StorageJsonContext.Default.GetTypeInfo(type)!;
            Assert.Equal(expected, JsonSerializer.SerializeToUtf8Bytes(value, info));
            Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize(expected, type), type),
                JsonSerializer.Serialize(JsonSerializer.Deserialize(expected, info), info));
        }
    }

    // Test-only reflection generates populated nested records/lists for all 12 log kinds.
    private static object? Fixture(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } inner) return Fixture(inner);
        if (type == typeof(string)) return "中文 <&> \\\" 😀";
        if (type == typeof(DateTimeOffset)) return Now;
        if (type == typeof(TimeSpan)) return TimeSpan.FromSeconds(1.25);
        if (type == typeof(bool)) return true;
        if (type == typeof(object)) return new MonitoringCalibrationMetric(Now, 1.25, 3, 300, 112, true, 100, 90, 0.25, 20, 5, 6, true, false);
        if (type.IsEnum) return Enum.GetValues(type).GetValue(1);
        if (type.IsPrimitive || type == typeof(decimal)) return Convert.ChangeType(42, type);
        if (type.IsGenericType && type.GetGenericArguments().Length == 2)
        {
            var args = type.GetGenericArguments();
            var dictionary = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args))!;
            dictionary.Add(Fixture(args[0])!, Fixture(args[1]));
            return dictionary;
        }
        if (type.IsArray || type.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
        {
            var element = type.IsArray ? type.GetElementType()! : type.GetGenericArguments()[0];
            var array = Array.CreateInstance(element, 2);
            array.SetValue(Fixture(element), 0); array.SetValue(Fixture(element), 1);
            return array;
        }
        var constructor = type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(ctor => !ctor.GetParameters().Any(p => p.ParameterType == type)).OrderByDescending(ctor => ctor.GetParameters().Length).First();
        var result = constructor.Invoke(constructor.GetParameters().Select(p => Fixture(p.ParameterType)).ToArray());
        foreach (var property in type.GetProperties().Where(p => p.SetMethod is not null)) property.SetValue(result, Fixture(property.PropertyType));
        return result;
    }

    [Fact]
    public void LargeLearningWriteAndReadDoNotRetainLargePooledBuffers()
    {
        var directory = NewDirectory();
        var path = Path.Combine(directory, "learning.json");
        var data = Learning();
        var store = new BenefitLearningStore(path);
        // Warm metadata and small serializer buffers, not the large document.
        store.Save([]);
        Collect();
        var before = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        store.Save(data.Records, data.DismissedSuggestionIds, data.FamilyStableRecords);
        var length = new FileInfo(path).Length;
        Assert.True(length >= 1_100_000, $"Fixture is only {length} bytes.");
        Collect();
        output.WriteLine($"Write LOH delta {GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes - before}");
        var loaded = store.LoadWithStatus();
        Assert.Null(loaded.ErrorMessage);
        Assert.Equal(250, loaded.Records.Count);
        Collect();
        var after = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        output.WriteLine($"Learning file {length} bytes; LOH before {before}, after {after}, delta {after - before} bytes.");
        Assert.True(after - before <= 256 * 1024, $"LOH grew by {after - before} bytes.");
        GC.KeepAlive(data);
    }

    [Theory]
    [InlineData("{\"a\":1,\"b\":[null,true,false,-1.25e10,\"中文😀\"]}")]
    [InlineData("null")]
    [InlineData("[]")]
    public void TokenReaderMatchesFrameworkDom(string json)
    {
        var path = Path.Combine(NewDirectory(), "node.json");
        File.WriteAllText(path, json, Encoding.Unicode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), StreamingJson.ReadNode(path)));
    }

    [Theory]
    [InlineData("{\"AutoOptimization\":null}")]
    [InlineData("{\"Profile\":\"Turbo\"}")]
    [InlineData("{\"CustomProfiles\":42}")]
    [InlineData("{\"AutoOptimization\":true,\"UnknownFuture\":{\"a\":1}}")]
    [InlineData("{\"CustomProfiles\":null,\"ActiveCustomProfileId\":null}")]
    public void SettingsDomDecodingRetainsOriginalSuccessOrFailure(string json)
    {
        LocalSettings? original = null, current = null;
        var oldError = Record.Exception(() => original = JsonNode.Parse(json)!.Deserialize<LocalSettings>());
        var newError = Record.Exception(() => current = StreamingJson.ReadSettings(JsonNode.Parse(json)!.AsObject(), StorageJsonContext.Indented.Options));
        Assert.Equal(oldError is null, newError is null);
        if (oldError is null) Assert.Equal(JsonSerializer.Serialize(LocalSettingsStore.Normalize(original!)),
            JsonSerializer.Serialize(LocalSettingsStore.Normalize(current!)));
    }

    [Fact]
    public void DuplicatePropertiesRemainRejectedBySettingsLoad()
    {
        const string json = "{\"SettingsVersion\":7,\"AutoOptimization\":true,\"AutoOptimization\":false}";
        // The original store first accesses SettingsVersion, forcing JsonObject's
        // duplicate-key validation before Deserialize can apply last-value wins.
        Assert.Throws<ArgumentException>(() => JsonNode.Parse(json)!["SettingsVersion"]);
        var path = Path.Combine(NewDirectory(), "duplicate.json");
        File.WriteAllText(path, json);
        Assert.NotNull(new LocalSettingsStore(path).LoadWithStatus().ErrorMessage);
        File.WriteAllText(path, "{\"SettingsVersion\":7,\"UnknownFuture\":{\"a\":1,\"a\":2}}");
        Assert.Null(new LocalSettingsStore(path).LoadWithStatus().ErrorMessage);
    }

    [Fact]
    public void TokenReaderHandlesChunkBoundariesLongTokensAndCorruptInput()
    {
        var path = Path.Combine(NewDirectory(), "boundaries.json");
        var json = JsonSerializer.Serialize(new { Text = new string('中', 40000) + "😀", Values = Enumerable.Range(0, 5000) });
        File.WriteAllText(path, json);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), StreamingJson.ReadNode(path)));
        foreach (var corrupt in new[] { "", "{", "[1,]", "{} {}", "{\"a\":01}", "/*comment*/{}" })
        {
            File.WriteAllText(path, corrupt);
            Assert.ThrowsAny<JsonException>(() => StreamingJson.ReadNode(path));
        }
    }

    [Fact]
    public void StreamingReadsRetainBomDetectedLegacyEncodings()
    {
        var directory = NewDirectory();
        var document = new ReboundHistoryDocument(1, DateTimeOffset.UtcNow, []);
        var path = Path.Combine(directory, "legacy.json");
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32 })
        {
            File.WriteAllText(path, JsonSerializer.Serialize(document), encoding);
            var loaded = new ReboundHistoryStore(path).LoadWithStatus(document.SavedAtUtc);
            Assert.Null(loaded.ErrorMessage);
            Assert.Equal(document.SavedAtUtc, loaded.History!.SavedAtUtc);
        }
    }

    [Fact]
    public void GeneratedSettingsDomMatchesExistingProtocolOptions()
    {
        var settings = Settings();
        var expected = JsonSerializer.SerializeToNode(settings, MuseRAM.Engine.Protocol.EngineJsonContext.Default.LocalSettings);
        var current = StreamingJson.SettingsNode(settings, MuseRAM.Engine.Protocol.EngineJsonContext.Default.Options);
        Assert.True(JsonNode.DeepEquals(expected, current), string.Join(",", current.Where(pair =>
            !JsonNode.DeepEquals(pair.Value, expected![pair.Key])).Select(pair => pair.Key)));
        Assert.Equal(expected!.ToJsonString(), current.ToJsonString());
    }

    [Fact]
    public void ContextsUseOnlyGeneratedResolversAndCoverEverySettingsField()
    {
        foreach (var context in new System.Text.Json.Serialization.JsonSerializerContext[]
            { StorageJsonContext.Default, StorageJsonContext.Indented, SyncJsonContext.Default, UpdateJsonContext.Default,
                MuseRAM.Engine.Protocol.EngineJsonContext.Default })
            Assert.Same(context, context.Options.TypeInfoResolver);
        foreach (var property in typeof(LocalSettings).GetProperties())
            Assert.NotNull(StorageJsonContext.Default.GetTypeInfo(property.PropertyType));
        Assert.Throws<NotSupportedException>(() => JsonSerializer.Serialize(new Unregistered(), StorageJsonContext.Default.Options));
        var forbidden = new[] { "Microsoft.CSharp", "System.Linq.Expressions", "System.Reflection.Emit", "System.Reflection.Emit.Lightweight" };
        foreach (var assembly in new[] { typeof(EngineHost).Assembly, typeof(ProcessSnapshot).Assembly })
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => forbidden.Contains(reference.Name));
    }

    private sealed record Unregistered;

    [Fact]
    public void UpdateManifestRetainsCaseInsensitiveAndUnknownFieldHandling()
    {
        const string json = "{\"version\":\"1.2.3\",\"downloadURL\":\"https://example.com/app.exe\",\"SHA256\":\"abc\",\"releaseNotes\":\"中文 <&>\",\"future\":42}";
        var original = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var old = JsonSerializer.Deserialize<UpdateFeedClient.UpdateManifest>(json, original);
        var current = JsonSerializer.Deserialize(json, UpdateJsonContext.Default.UpdateManifest);
        Assert.Equal(JsonSerializer.Serialize(old, original), JsonSerializer.Serialize(current, UpdateJsonContext.Default.UpdateManifest));
    }

    [Fact]
    public void CalibrationSerializationFailureDoesNotAppendPartialLine()
    {
        var directory = NewDirectory();
        var path = Path.Combine(directory, "calibration.jsonl");
        File.WriteAllText(path, "previous\n");
        var metric = new MonitoringCalibrationMetric(Now, double.NaN, 3, 1, 1, false, 0, 0, 0, 0, 0, 0, false, false);
        Assert.Throws<ArgumentException>(() => new CalibrationMetricsStore(path).AppendMonitoring(metric));
        Assert.Equal("previous\n", File.ReadAllText(path));
    }

    [Fact]
    public void SerializationFailureDoesNotTruncatePreviousTemporaryFile()
    {
        var path = Path.Combine(NewDirectory(), "settings.json");
        File.WriteAllText(path + ".tmp", "interrupted");
        Assert.Throws<ArgumentException>(() => new LocalSettingsStore(path).Save(new LocalSettings { SidebarWidth = double.NaN }));
        Assert.Equal("interrupted", File.ReadAllText(path + ".tmp"));
    }

    private static void Collect() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
    private static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MuseRAM-memory3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
