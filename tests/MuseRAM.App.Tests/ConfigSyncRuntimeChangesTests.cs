using System.Text.Json;
using MuseRAM.Engine.ConfigSync;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class ConfigSyncRuntimeChangesTests
{
    public static IEnumerable<object[]> ProfileFields() => SyncCatalog.Fields
        .Where(field => field.Category == SyncCategory.Profiles).Select(field => new object[] { field.PropertyName });

    [Theory]
    [MemberData(nameof(ProfileFields))]
    public void EveryProfilesFieldChangeResetsScheduledAnchorWithoutMutatingInput(string name)
    {
        var previous = new LocalSettings();
        var current = previous.DeepClone();
        var property = typeof(LocalSettings).GetProperty(name)!;
        var type = property.PropertyType;
        object value;
        if (type == typeof(bool)) value = !(bool)property.GetValue(current)!;
        else if (type == typeof(int)) value = (int)property.GetValue(current)! + 1;
        else if (type == typeof(string)) value = "changed";
        else if (type.IsEnum) value = Enum.GetValues(type).Cast<object>().First(value => !Equals(value, property.GetValue(current)));
        else if (name == nameof(LocalSettings.CustomProfiles)) value = new List<CustomOptimizationProfile>
            { CustomProfilePolicy.Create(OptimizationProfile.Turbo, "New profile", 0) };
        else if (name == nameof(LocalSettings.CustomStableStateSuppressionProfiles)) value = new List<CustomStableStateSuppressionProfile>
            { CustomStableStateSuppressionProfilePolicy.Create(OptimizationProfile.Turbo, "New stable profile", 0) };
        else if (name == nameof(LocalSettings.CustomStableStateSuppression)) value = current.CustomStableStateSuppression with
            { MinimumSamples = current.CustomStableStateSuppression.MinimumSamples + 1 };
        else if (name == nameof(LocalSettings.SystemCleanRules)) value = current.SystemCleanRules with { FileCacheMinutes = 30 };
        else throw new InvalidOperationException("Add a mutation fixture for the new Profiles field: " + name);
        property.SetValue(current, value);
        var before = JsonSerializer.Serialize(previous);
        var after = JsonSerializer.Serialize(current);
        var changes = ConfigRuntimeChanges.Compute(previous, current);
        Assert.True(changes.ResetScheduledOptimizationAnchor);
        Assert.Equal(before, JsonSerializer.Serialize(previous));
        Assert.Equal(after, JsonSerializer.Serialize(current));
    }

    [Fact]
    public void ActiveCustomProfileContentChangesResetScheduledAnchor()
    {
        var profile = CustomProfilePolicy.Create(OptimizationProfile.Turbo, "Active", 0);
        var previous = new LocalSettings { CustomProfiles = new() { profile }, ActiveCustomProfileId = profile.Id };
        var current = previous.DeepClone();
        current.CustomProfiles[0].Settings = current.CustomProfiles[0].Settings with { IgnoreMemoryPressureThreshold = true };
        Assert.True(ConfigRuntimeChanges.Compute(previous, current).ResetScheduledOptimizationAnchor);
    }

    [Theory]
    [InlineData(nameof(LocalSettings.GlobalReclaimIntervalEnabled))]
    [InlineData(nameof(LocalSettings.GlobalReclaimIntervalMinutes))]
    [InlineData(nameof(LocalSettings.GlobalReclaimStartupDelayEnabled))]
    [InlineData(nameof(LocalSettings.GlobalReclaimStartupDelayMinutes))]
    public void GlobalReclaimIntervalAndStartupDelayAreIndependent(string name)
    {
        var previous = new LocalSettings { GlobalReclaimStartupDelayEnabled = true };
        var current = previous.DeepClone();
        var property = typeof(LocalSettings).GetProperty(name)!;
        property.SetValue(current, property.PropertyType == typeof(bool)
            ? !(bool)property.GetValue(current)! : (object)((int)property.GetValue(current)! + 1));
        var changes = ConfigRuntimeChanges.Compute(previous, current);
        var interval = name.Contains("Interval", StringComparison.Ordinal);
        Assert.Equal(interval, changes.ResetGlobalReclaimIntervalAnchor);
        Assert.Equal(!interval, changes.RecomputeGlobalReclaimStartupDelay);
        Assert.True(changes.ResetScheduledOptimizationAnchor);
        Assert.False(changes.ResetLongIdleOptimization);
        Assert.False(changes.LiftBackgroundMemoryCaps);
    }

    [Theory]
    [InlineData(nameof(LocalSettings.LongIdleOptimizationEnabled))]
    [InlineData(nameof(LocalSettings.LongIdleOptimizationMinutes))]
    public void LongIdleSettingChangesResetOnlyLongIdleAndScheduledTimers(string name)
    {
        var previous = new LocalSettings();
        var current = previous.DeepClone();
        if (name == nameof(LocalSettings.LongIdleOptimizationEnabled)) current.LongIdleOptimizationEnabled = true;
        else current.LongIdleOptimizationMinutes++;
        Assert.Equal(new ConfigRuntimeChangeFlags(true, false, false, true, false), ConfigRuntimeChanges.Compute(previous, current));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void BackgroundCapsAreLiftedOnlyWhenDisabled(bool before, bool after, bool lift)
    {
        Assert.Equal(new ConfigRuntimeChangeFlags(false, false, false, false, lift), ConfigRuntimeChanges.Compute(
            new LocalSettings { BackgroundMemoryCapEnabled = before }, new LocalSettings { BackgroundMemoryCapEnabled = after }));
    }

    [Fact]
    public void NoChangesOrChangesOutsideProfilesLeaveTimersAlone()
    {
        var previous = new LocalSettings();
        var current = previous.DeepClone();
        var none = new ConfigRuntimeChangeFlags(false, false, false, false, false);
        Assert.Equal(none, ConfigRuntimeChanges.Compute(previous, current));
        current.LanguageCode = "en";
        current.LightTheme = false;
        current.StartWithWindows = true;
        current.WindowWidth = 999;
        Assert.Equal(none, ConfigRuntimeChanges.Compute(previous, current));
    }
}
