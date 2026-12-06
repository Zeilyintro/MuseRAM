using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed class BenefitLearningStore
{
    private const int MaximumEntries = 250;
    private const int MaximumLearningSamples = 100;
    internal const int CurrentSchemaVersion = 6;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private bool _writesBlocked;

    public BenefitLearningStore(string? path = null)
    {
        _path = path ?? AppDataPaths.BenefitLearningFile;
    }

    public IReadOnlyList<ApplicationBenefitLearningRecord> Load() => LoadWithStatus().Records;

    public BenefitLearningLoadResult LoadWithStatus()
    {
        if (!File.Exists(_path))
            return new BenefitLearningLoadResult(Array.Empty<ApplicationBenefitLearningRecord>(), false, null);

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(_path)) ??
                throw new InvalidDataException("Benefit-learning data is empty.");
            var sourceVersion = node is JsonArray
                ? 0
                : node["SchemaVersion"] is null
                    ? 0
                    : node["SchemaVersion"]!.GetValue<int>();
            if (sourceVersion > CurrentSchemaVersion)
                throw new InvalidDataException($"Benefit-learning version {sourceVersion} is newer than supported version {CurrentSchemaVersion}.");

            var recordsNode = node switch
            {
                JsonArray array => array,
                JsonObject root when root["Records"] is JsonArray array => array,
                _ => throw new InvalidDataException("Benefit-learning data must contain a records array.")
            };
            var sourceRecords = recordsNode.Deserialize<List<ApplicationBenefitLearningRecord>>(JsonOptions) ??
                new List<ApplicationBenefitLearningRecord>();
            var records = Normalize(sourceRecords);
            if (sourceVersion < 4)
            {
                records = records.Select(record => record with
                {
                    StableWorkingSetSamplesBytes = Array.Empty<long>(),
                    StableLastObservedAt = null,
                    LastStableLaunchSignature = null
                }).ToArray();
            }
            var familyStableRecords = node is JsonObject stableRoot &&
                                      stableRoot["FamilyStableRecords"] is JsonArray stableArray
                ? stableArray.Deserialize<List<ApplicationStableLearningRecord>>(JsonOptions) ?? new()
                : new List<ApplicationStableLearningRecord>();
            var dismissedSuggestionIds = node is JsonObject documentRoot &&
                                         documentRoot["DismissedSuggestionIds"] is JsonArray dismissedArray
                ? dismissedArray.Deserialize<List<string>>(JsonOptions) ?? new List<string>()
                : new List<string>();
            dismissedSuggestionIds = MigrateSuggestionIds(dismissedSuggestionIds, sourceRecords).ToList();
            var migrated = sourceVersion < CurrentSchemaVersion;
            if (migrated)
            {
                File.Copy(_path, _path + ".bak", true);
                Save(records, dismissedSuggestionIds, familyStableRecords);
            }
            DeleteMigrationBackup();
            return new BenefitLearningLoadResult(records, migrated, null)
            {
                DismissedSuggestionIds = NormalizeSuggestionIds(dismissedSuggestionIds),
                FamilyStableRecords = NormalizeFamilyStableRecords(familyStableRecords)
            };
        }
        catch (Exception exception)
        {
            _writesBlocked = true;
            return new BenefitLearningLoadResult(
                Array.Empty<ApplicationBenefitLearningRecord>(),
                false,
                exception.Message);
        }
    }

    public void Save(
        IEnumerable<ApplicationBenefitLearningRecord> records,
        IEnumerable<string>? dismissedSuggestionIds = null,
        IEnumerable<ApplicationStableLearningRecord>? familyStableRecords = null)
    {
        if (_writesBlocked)
            throw new InvalidOperationException("Benefit-learning data cannot be saved because the existing file could not be loaded safely.");
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = _path + ".tmp";
        var document = new BenefitLearningDocument(CurrentSchemaVersion, Normalize(records))
        {
            DismissedSuggestionIds = NormalizeSuggestionIds(dismissedSuggestionIds),
            FamilyStableRecords = NormalizeFamilyStableRecords(familyStableRecords)
        };
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(document, JsonOptions));
        File.Move(temporaryPath, _path, true);
    }

    private void DeleteMigrationBackup()
    {
        try
        {
            var backupPath = _path + ".bak";
            if (File.Exists(backupPath)) File.Delete(backupPath);
        }
        catch
        {
            // A stale migration backup must not prevent valid learning data from loading.
        }
    }

    private static ApplicationBenefitLearningRecord[] Normalize(
        IEnumerable<ApplicationBenefitLearningRecord>? records) => (records ?? Array.Empty<ApplicationBenefitLearningRecord>())
        .Where(record => !string.IsNullOrWhiteSpace(record.FamilyKey))
        .Select(NormalizeIdentity)
        .GroupBy(
            record => string.IsNullOrWhiteSpace(record.ComponentKey) ? record.FamilyKey : record.ComponentKey!,
            StringComparer.OrdinalIgnoreCase)
        .Select(MergeRecords)
        .OrderByDescending(record => record.LastObservedAt)
        .Take(MaximumEntries)
        .ToArray();

    private static ApplicationBenefitLearningRecord NormalizeIdentity(
        ApplicationBenefitLearningRecord record)
    {
        if (InstalledApplicationIdentity.TryResolveWindowsPackage(record.ExecutablePath, out var package))
        {
            return record with
            {
                FamilyKey = package.FamilyKey,
                ComponentKey = string.IsNullOrWhiteSpace(record.ComponentKey)
                    ? null
                    : ApplicationComponentIdentity.ForExecutable(package.FamilyKey, record.ExecutablePath)
            };
        }
        if (!InstalledApplicationIdentity.TryResolveVersionedDirectory(
                record.ExecutablePath, out var versioned)) return record;
        return record with
        {
            FamilyKey = versioned.FamilyKey,
            ComponentKey = string.IsNullOrWhiteSpace(record.ComponentKey)
                ? null
                : ApplicationComponentIdentity.ForExecutable(versioned.FamilyKey, record.ExecutablePath)
        };
    }

    private static ApplicationBenefitLearningRecord MergeRecords(
        IGrouping<string, ApplicationBenefitLearningRecord> group)
    {
        var records = group.OrderBy(record => record.LastObservedAt).ToArray();
        var validRecords = records.Where(record => record.ValidSampleCount > 0).ToArray();
        var contributingRecords = validRecords.Length > 0 ? validRecords : records;
        var newest = contributingRecords[^1];
        var weights = contributingRecords
            .Select(record => Math.Max(1, validRecords.Length > 0
                ? record.ValidSampleCount
                : record.SampleCount))
            .ToArray();
        var totalWeight = weights.Sum();
        var validSampleCount = Math.Min(
            MaximumLearningSamples,
            validRecords.Sum(record => Math.Max(0, record.ValidSampleCount)));
        var sampleCount = validRecords.Length > 0
            ? validSampleCount
            : Math.Min(MaximumLearningSamples, records.Sum(record => Math.Max(0, record.SampleCount)));
        var lateWorkingSetSamples = contributingRecords
            .SelectMany(record => record.LateWorkingSetSamplesBytes ?? Array.Empty<long>())
            .Where(value => value > 0)
            .TakeLast(MaximumLearningSamples)
            .ToArray();
        var stableRecords = contributingRecords
            .Where(record => (record.StableWorkingSetSamplesBytes ?? Array.Empty<long>()).Any(value => value > 0))
            .ToArray();
        var stableWorkingSetSamples = stableRecords
            .SelectMany(record => record.StableWorkingSetSamplesBytes ?? Array.Empty<long>())
            .Where(value => value > 0)
            .TakeLast(MaximumLearningSamples)
            .ToArray();
        var latestStableRecord = stableRecords.LastOrDefault();
        var recentBackoffRate = WeightedAverage(
            contributingRecords,
            weights,
            totalWeight,
            record => record.RecentBackoffRate);
        var recentQuickReturnRate = WeightedAverage(
            contributingRecords,
            weights,
            totalWeight,
            record => record.RecentQuickReturnRate);

        return newest with
        {
            AverageOutcomeMultiplier = WeightedAverage(contributingRecords, weights, totalWeight, record => record.AverageOutcomeMultiplier),
            SampleCount = sampleCount,
            QuickReturnCount = Math.Clamp(
                (int)Math.Round(recentQuickReturnRate * sampleCount),
                0,
                sampleCount),
            AverageReleasedBytes = WeightedLong(contributingRecords, weights, totalWeight, record => record.AverageReleasedBytes),
            AverageRetainedBytes = WeightedLong(contributingRecords, weights, totalWeight, record => record.AverageRetainedBytes),
            AverageLateWorkingSetBytes = WeightedLong(contributingRecords, weights, totalWeight, record => record.AverageLateWorkingSetBytes),
            AverageReboundPercent = WeightedAverage(contributingRecords, weights, totalWeight, record => record.AverageReboundPercent),
            BackoffTriggerCount = Math.Clamp(
                (int)Math.Round(recentBackoffRate * validSampleCount),
                0,
                validSampleCount),
            DistinctLaunchCount = Math.Min(MaximumLearningSamples, contributingRecords.Sum(record => Math.Max(0, record.DistinctLaunchCount))),
            LegacySampleCount = validRecords.Length > 0
                ? 0
                : Math.Min(MaximumLearningSamples, records.Sum(record => Math.Max(record.LegacySampleCount, record.SampleCount))),
            ValidSampleCount = validSampleCount,
            RecentBackoffRate = recentBackoffRate,
            RecentQuickReturnRate = recentQuickReturnRate,
            LateWorkingSetSamplesBytes = lateWorkingSetSamples,
            StableWorkingSetSamplesBytes = stableWorkingSetSamples,
            StableLastObservedAt = latestStableRecord?.StableLastObservedAt,
            LastStableLaunchSignature = latestStableRecord?.LastStableLaunchSignature
        };
    }

    private static double WeightedAverage(
        IReadOnlyList<ApplicationBenefitLearningRecord> records,
        IReadOnlyList<int> weights,
        int totalWeight,
        Func<ApplicationBenefitLearningRecord, double> selector) =>
        records.Select((record, index) => selector(record) * weights[index]).Sum() / Math.Max(1, totalWeight);

    private static long WeightedLong(
        IReadOnlyList<ApplicationBenefitLearningRecord> records,
        IReadOnlyList<int> weights,
        int totalWeight,
        Func<ApplicationBenefitLearningRecord, long> selector)
    {
        var value = records.Select((record, index) => (double)Math.Max(0, selector(record)) * weights[index]).Sum() /
                    Math.Max(1, totalWeight);
        return (long)Math.Clamp(Math.Round(value), 0d, long.MaxValue);
    }

    private static IEnumerable<string> MigrateSuggestionIds(
        IEnumerable<string> values,
        IEnumerable<ApplicationBenefitLearningRecord> records)
    {
        var replacements = records
            .Where(record => !string.IsNullOrWhiteSpace(record.ComponentKey))
            .Select(record => (Old: record.ComponentKey!, New: NormalizeIdentity(record).ComponentKey))
            .Where(pair => !string.IsNullOrWhiteSpace(pair.New) &&
                           !string.Equals(pair.Old, pair.New, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var value in values)
        {
            var migrated = value;
            foreach (var replacement in replacements)
                migrated = migrated.Replace(replacement.Old, replacement.New!, StringComparison.OrdinalIgnoreCase);
            yield return migrated;
        }
    }

    private static string[] NormalizeSuggestionIds(IEnumerable<string>? values) =>
        (values ?? Array.Empty<string>())
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => value.Trim().ToLowerInvariant())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(500)
        .ToArray();

    private static ApplicationStableLearningRecord[] NormalizeFamilyStableRecords(
        IEnumerable<ApplicationStableLearningRecord>? records) =>
        (records ?? Array.Empty<ApplicationStableLearningRecord>())
        .Where(record => !string.IsNullOrWhiteSpace(record.FamilyKey))
        .Select(NormalizeFamilyStableRecord)
        .Where(record => record.StableWorkingSetSamplesBytes.Count > 0 &&
                         record.StableLastObservedAt.HasValue &&
                         record.ComponentKeys.Count > 0)
        .GroupBy(ApplicationStableScopeIdentity.For, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.OrderByDescending(record => record.StableLastObservedAt).First())
        .OrderByDescending(record => record.StableLastObservedAt)
        .Take(MaximumEntries)
        .ToArray();

    private static ApplicationStableLearningRecord NormalizeFamilyStableRecord(
        ApplicationStableLearningRecord record)
    {
        var familyKey = record.FamilyKey.Trim();
        var componentKeys = (record.ComponentKeys ?? Array.Empty<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (TryNormalizeVersionedStableIdentity(componentKeys, out var versionedFamilyKey,
                out var versionedComponentKeys))
        {
            familyKey = versionedFamilyKey;
            componentKeys = versionedComponentKeys;
        }
        var hadMetadata = (record.StableSamples ?? Array.Empty<ApplicationStableSample>()).Count > 0;
        var samples = StableAnchorLearningPolicy.NormalizeSamples(record)
            .TakeLast(StableWorkingSetLearningPolicy.MaximumRecentSamples)
            .ToArray();
        var generation = hadMetadata ? Math.Max(0, record.AnchorGeneration) : 1;
        var baseline = hadMetadata
            ? Math.Max(0, record.AnchorGenerationBaselineBytes)
            : samples.Length == 0
                ? 0
                : StableWorkingSetLearningPolicy.Median(samples
                    .Select(sample => sample.WorkingSetBytes)
                    .OrderBy(value => value)
                    .ToArray());
        return record with
        {
            FamilyKey = familyKey,
            StableWorkingSetSamplesBytes = samples.Select(sample => sample.WorkingSetBytes).ToArray(),
            StableSamples = samples,
            AnchorGeneration = generation,
            AnchorGenerationBaselineBytes = baseline,
            ComponentKeys = componentKeys,
            LastStableLaunchSignature = string.IsNullOrWhiteSpace(record.LastStableLaunchSignature)
                ? null
                : record.LastStableLaunchSignature.Trim()
        };
    }

    private static bool TryNormalizeVersionedStableIdentity(
        IReadOnlyList<string> componentKeys,
        out string familyKey,
        out string[] normalizedComponentKeys)
    {
        familyKey = string.Empty;
        normalizedComponentKeys = Array.Empty<string>();
        const string separator = "|component:";
        var resolved = new List<(string FamilyKey, string ComponentKey)>();
        foreach (var componentKey in componentKeys)
        {
            var separatorIndex = componentKey.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (separatorIndex < 0) return false;
            var executablePath = componentKey[(separatorIndex + separator.Length)..];
            if (!InstalledApplicationIdentity.TryResolveVersionedDirectory(executablePath, out var versioned))
                return false;
            resolved.Add((
                versioned.FamilyKey,
                ApplicationComponentIdentity.ForExecutable(versioned.FamilyKey, executablePath)));
        }
        if (resolved.Count == 0 || resolved.Any(item => !string.Equals(
                item.FamilyKey, resolved[0].FamilyKey, StringComparison.OrdinalIgnoreCase))) return false;
        familyKey = resolved[0].FamilyKey;
        normalizedComponentKeys = resolved.Select(item => item.ComponentKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return true;
    }
}

public sealed record BenefitLearningDocument(
    int SchemaVersion,
    IReadOnlyList<ApplicationBenefitLearningRecord> Records)
{
    public IReadOnlyList<string> DismissedSuggestionIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<ApplicationStableLearningRecord> FamilyStableRecords { get; init; } =
        Array.Empty<ApplicationStableLearningRecord>();
}

public sealed record BenefitLearningLoadResult(
    IReadOnlyList<ApplicationBenefitLearningRecord> Records,
    bool Migrated,
    string? ErrorMessage)
{
    public IReadOnlyList<string> DismissedSuggestionIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<ApplicationStableLearningRecord> FamilyStableRecords { get; init; } =
        Array.Empty<ApplicationStableLearningRecord>();
}
