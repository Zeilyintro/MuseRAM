using System.Text.Json;

namespace MuseRAM.Engine.ConfigSync;

public sealed record ConfigRuntimeChangeFlags(
    bool ResetScheduledOptimizationAnchor,
    bool ResetGlobalReclaimIntervalAnchor,
    bool RecomputeGlobalReclaimStartupDelay,
    bool ResetLongIdleOptimization,
    bool LiftBackgroundMemoryCaps);

public static class ConfigRuntimeChanges
{
    /// <summary>Only compares configuration; does not normalize, mutate, access IO, or read a clock.</summary>
    public static ConfigRuntimeChangeFlags Compute(LocalSettings previous, LocalSettings current)
    {
        var profilesChanged = SyncCatalog.Fields.Where(field => field.Category == SyncCategory.Profiles)
            .Any(field =>
            {
                var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
                var info = StorageJsonContext.Default.GetTypeInfo(property.PropertyType)!;
                var before = property.GetValue(previous);
                var after = property.GetValue(current);
                // A profile collection may be large; compare its serialized entries
                // in order without encoding a complete second copy of both lists.
                if (before is System.Collections.IList oldItems && after is System.Collections.IList newItems)
                {
                    if (oldItems.Count != newItems.Count) return true;
                    var element = StorageJsonContext.Default.GetTypeInfo(property.PropertyType.GetGenericArguments()[0])!;
                    for (var i = 0; i < oldItems.Count; i++)
                        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(oldItems[i], element),
                            JsonSerializer.SerializeToElement(newItems[i], element))) return true;
                    return false;
                }
                return !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(before, info),
                    JsonSerializer.SerializeToElement(after, info));
            });
        return new ConfigRuntimeChangeFlags(
            ResetScheduledOptimizationAnchor: profilesChanged,
            ResetGlobalReclaimIntervalAnchor:
                previous.GlobalReclaimIntervalEnabled != current.GlobalReclaimIntervalEnabled ||
                previous.GlobalReclaimIntervalMinutes != current.GlobalReclaimIntervalMinutes,
            RecomputeGlobalReclaimStartupDelay:
                previous.GlobalReclaimStartupDelayEnabled != current.GlobalReclaimStartupDelayEnabled ||
                previous.GlobalReclaimStartupDelayMinutes != current.GlobalReclaimStartupDelayMinutes,
            ResetLongIdleOptimization:
                previous.LongIdleOptimizationEnabled != current.LongIdleOptimizationEnabled ||
                previous.LongIdleOptimizationMinutes != current.LongIdleOptimizationMinutes,
            LiftBackgroundMemoryCaps: previous.BackgroundMemoryCapEnabled && !current.BackgroundMemoryCapEnabled);
    }
}
