using System.Collections;
using System.Text.Json;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

internal static class ReflectionSyncMerge
{
    /// <summary>Document entry point: reject unsupported envelopes before considering any items.</summary>
    public static SyncMergePlan Plan(SyncDocument local, SyncDocument remote, SyncMergeMode mode)
    {
        foreach (var document in new[] { local, remote })
        {
            if (document.Format != SyncDocument.CurrentFormat)
                return new SyncMergePlan { Status = ConfigFileReadStatus.InvalidFormat, Error = "Expected museram-config." };
            if (document.SchemaVersion > SyncDocument.CurrentSchemaVersion)
                return new SyncMergePlan { Status = ConfigFileReadStatus.UnsupportedVersion, Error = "The configuration schema is newer than this application supports." };
            if (document.SchemaVersion < 1 || document.Items is null)
                return new SyncMergePlan { Status = ConfigFileReadStatus.Corrupt, Error = "Invalid configuration envelope." };
        }
        return Plan(local.Items, remote.Items, mode);
    }

    /// <summary>Items must come from Capture or a successfully validated ConfigFile.Read.</summary>
    public static SyncMergePlan Plan(IReadOnlyList<SyncItem> local, IReadOnlyList<SyncItem> remote, SyncMergeMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var originals = Index(local);
        var merged = new Dictionary<string, SyncItem>(originals, StringComparer.Ordinal);
        foreach (var (key, candidate) in Index(remote))
            if (mode == SyncMergeMode.ImportFile || !merged.TryGetValue(key, out var current) || Compare(candidate, current) > 0)
                merged[key] = candidate;
        var changes = new List<SyncChange>();
        foreach (var item in merged.Values.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            originals.TryGetValue(item.Key, out var previous);
            var wasPresent = previous is not null && !previous.Deleted;
            if (item.Deleted)
            {
                if (wasPresent) changes.Add(new SyncChange(item.Key, item.Category, SyncChangeKind.Deleted));
            }
            else if (!wasPresent) changes.Add(new SyncChange(item.Key, item.Category, SyncChangeKind.Added));
            else if (SyncJson.Hash(item.Value, false) != SyncJson.Hash(previous!.Value, false))
                changes.Add(new SyncChange(item.Key, item.Category, SyncChangeKind.Modified));
        }
        return new SyncMergePlan { Mode = mode, Items = merged.Values.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray(), Changes = changes };
    }

    public static LocalSettings Apply(LocalSettings current, SyncMergePlan plan, KnownFolderMap folders)
    {
        var result = current.DeepClone();
        plan.SkippedItems = Array.Empty<SyncSkippedItem>();
        plan.ConflictItems = Array.Empty<SyncSkippedItem>();
        if (plan.Status != ConfigFileReadStatus.Success) return result;
        var skipped = new List<SyncSkippedItem>();
        var conflicts = new List<SyncSkippedItem>();
        var originalKeys = ReflectionSyncItems.Capture(current, new SyncState(), DateTimeOffset.MinValue, folders).Items
            .Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        // Deletions free capacity first; replacements precede new IDs. SortOrder cannot
        // displace a local-only entry during an explicit import.
        foreach (var item in plan.Items.OrderBy(item => item.Deleted ? 0 : originalKeys.Contains(item.Key) ? 1 : 2)
                     .ThenBy(item => item.Key, StringComparer.Ordinal))
        {
            var field = SyncCatalog.Find(item.Key);
            if (field is null) continue;
            try
            {
                var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
                if (field.ItemPrefix is null)
                {
                    var value = item.Deleted ? property.GetValue(new LocalSettings()) : ReflectionSyncItemCodec.Parse(field, item, folders);
                    property.SetValue(result, value);
                }
                else
                {
                    // Parse before removing: a malformed replacement must leave the local entry intact.
                    var value = item.Deleted ? null : ReflectionSyncItemCodec.Parse(field, item, folders);
                    var list = (IList?)property.GetValue(result);
                    if (field.PropertyName == nameof(LocalSettings.ApplicationProtectionRules) && list is null)
                        list = ApplicationProtectionSettings.Resolve(result).ToList();
                    list ??= (IList)Activator.CreateInstance(property.PropertyType)!;
                    if (value is not null && plan.Mode == SyncMergeMode.ImportFile &&
                        ProfileConflict(list, value, item.Key, field, folders) is { } conflict)
                    {
                        conflicts.Add(new SyncSkippedItem(item.Key, conflict));
                        continue;
                    }
                    for (var index = list.Count - 1; index >= 0; index--)
                    {
                        var portable = ReflectionSyncItemCodec.Transform(list[index]!, folders, portable: true);
                        if (field.ItemPrefix + ReflectionSyncItemCodec.Identity(portable) == item.Key) list.RemoveAt(index);
                    }
                    if (value is not null) list.Add(value);
                    property.SetValue(result, list);
                }
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
            {
                skipped.Add(new SyncSkippedItem(item.Key, exception.Message));
            }
        }

        if (plan.Mode == SyncMergeMode.Automatic)
        {
            // Shared deterministic policy: accept the union in ordinal stable-key order,
            // independently of each peer's original list order and SortOrder values.
            foreach (var field in SyncCatalog.Fields.Where(field => field.ItemPrefix is not null))
            {
                var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
                if (property.GetValue(result) is not IList list) continue;
                var accepted = (IList)Activator.CreateInstance(property.PropertyType)!;
                foreach (var candidate in list.Cast<object>().OrderBy(value => ReflectionSyncItemCodec.Identity(
                             ReflectionSyncItemCodec.Transform(value, folders, portable: true)), StringComparer.Ordinal))
                {
                    var key = field.ItemPrefix + ReflectionSyncItemCodec.Identity(ReflectionSyncItemCodec.Transform(candidate, folders, portable: true));
                    if (ProfileConflict(accepted, candidate, key, field, folders) is { } conflict)
                        conflicts.Add(new SyncSkippedItem(key, conflict));
                    else accepted.Add(candidate);
                }
                property.SetValue(result, accepted);
            }
        }

        // Use the saving layer's authority: explicit protection rules derive the legacy mirror.
        result = LocalSettingsStore.Normalize(result);
        var saved = current.DeepClone();
        foreach (var field in SyncCatalog.Fields.Where(field => !field.IsSynced && field.PropertyName != nameof(LocalSettings.ProtectedPaths)))
        {
            var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
            // Restore from the original deep clone, avoiding shared mutable local-only lists.
            property.SetValue(result, property.GetValue(saved));
        }
        // Cross-entry policies can reject otherwise valid entries (duplicate profile names,
        // profile limits, anchor limits). Surface those losses instead of claiming application.
        var retainedKeys = ReflectionSyncItems.Capture(result, new SyncState(), DateTimeOffset.MinValue, folders)
            .Items.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var item in plan.Items.Where(item => !item.Deleted && SyncCatalog.Find(item.Key)?.ItemPrefix is not null))
            if (!retainedKeys.Contains(item.Key) && skipped.Concat(conflicts).All(skip => skip.Key != item.Key))
                conflicts.Add(new SyncSkippedItem(item.Key, "Entry was rejected by the existing settings normalization policies."));
        plan.SkippedItems = skipped;
        plan.ConflictItems = conflicts;
        // Count actual normalized changes, including active-profile fallbacks and derived fields.
        var before = ReflectionSyncItems.Capture(current, new SyncState(), DateTimeOffset.MinValue, folders).Items;
        var after = ReflectionSyncItems.Capture(result, new SyncState().WithItems(before), DateTimeOffset.MinValue, folders).Items;
        plan.Changes = Plan(before, after, SyncMergeMode.ImportFile).Changes;
        return result;
    }

    private static string? ProfileConflict(IList list, object value, string key, SyncField field, KnownFolderMap folders)
    {
        var other = list.Cast<object>().Where(candidate => field.ItemPrefix + ReflectionSyncItemCodec.Identity(
            ReflectionSyncItemCodec.Transform(candidate, folders, portable: true)) != key).ToArray();
        return value switch
        {
            CustomOptimizationProfile when other.Length >= CustomProfilePolicy.MaximumCustomProfiles => "Custom profile capacity reached.",
            CustomOptimizationProfile profile when !CustomProfilePolicy.IsUniqueName(other.Cast<CustomOptimizationProfile>(), profile.Name) => "Custom profile name conflicts with an existing or built-in profile.",
            CustomStableStateSuppressionProfile when other.Length >= CustomStableStateSuppressionProfilePolicy.MaximumCustomProfiles => "Stable-state profile capacity reached.",
            CustomStableStateSuppressionProfile profile when !CustomStableStateSuppressionProfilePolicy.IsUniqueName(other.Cast<CustomStableStateSuppressionProfile>(), profile.Name) => "Stable-state profile name conflicts with an existing or built-in profile.",
            ApplicationStableAnchorSetting when other.Length >= 250 => "Stable anchor capacity reached.",
            _ => null
        };
    }

    private static Dictionary<string, SyncItem> Index(IReadOnlyList<SyncItem> items)
    {
        var result = new Dictionary<string, SyncItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var field = SyncCatalog.Find(item.Key);
            if (field is null) continue;
            var normalized = item with { Category = field.Category!.Value, Value = item.Deleted ? null : item.Value };
            if (!result.TryGetValue(item.Key, out var previous) || Compare(normalized, previous) > 0) result[item.Key] = normalized;
        }
        return result;
    }

    private static int Compare(SyncItem left, SyncItem right)
    {
        var order = left.ModifiedUtc.CompareTo(right.ModifiedUtc);
        if (order != 0) return order;
        order = StringComparer.Ordinal.Compare(left.DeviceId, right.DeviceId);
        if (order != 0) return order;
        // Defend against duplicate records with identical author/time but different contents.
        order = left.Deleted.CompareTo(right.Deleted);
        return order != 0 ? order : StringComparer.Ordinal.Compare(SyncJson.Canonical(left.Value), SyncJson.Canonical(right.Value));
    }
}
