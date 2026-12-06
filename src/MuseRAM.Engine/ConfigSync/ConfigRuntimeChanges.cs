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
                return !JsonElement.DeepEquals(
                    JsonSerializer.SerializeToElement(property.GetValue(previous), property.PropertyType),
                    JsonSerializer.SerializeToElement(property.GetValue(current), property.PropertyType));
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
