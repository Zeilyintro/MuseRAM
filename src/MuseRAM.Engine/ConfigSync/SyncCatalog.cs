using System.Collections;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MuseRAM.Core;

namespace MuseRAM.Engine.ConfigSync;

public enum SyncCategory { General, Appearance, Profiles, ApplicationRules, Protection, MemoryCap }

public sealed record SyncField(string PropertyName, SyncCategory? Category, string? ItemPrefix = null)
{
    public bool IsSynced => Category.HasValue;
    internal Func<LocalSettings, object?> Read { get; init; } = null!;
    internal Action<LocalSettings, object?> Write { get; init; } = null!;
    internal Func<IList>? CreateList { get; init; }
    internal JsonTypeInfo TypeInfo { get; init; } = null!;
    internal JsonTypeInfo ValueTypeInfo { get; init; } = null!;
}

/// <summary>Explicit allowlist. Create on demand; no settings or reflection caches survive a sync.</summary>
public static class SyncCatalog
{
    public static IReadOnlyList<SyncField> Fields => new SyncField[]
    {
        Scalar(nameof(LocalSettings.LanguageCode), SyncCategory.General, s => s.LanguageCode, (s, v) => s.LanguageCode = v!),
        Scalar(nameof(LocalSettings.CloseButtonBehavior), SyncCategory.General, s => s.CloseButtonBehavior, (s, v) => s.CloseButtonBehavior = v!),
        Scalar(nameof(LocalSettings.TrayClickOpensMainWindow), SyncCategory.General, s => s.TrayClickOpensMainWindow, (s, v) => s.TrayClickOpensMainWindow = v!),
        Scalar(nameof(LocalSettings.KeepInterfaceProcessWhenClosed), SyncCategory.General, s => s.KeepInterfaceProcessWhenClosed, (s, v) => s.KeepInterfaceProcessWhenClosed = v!),
        Scalar(nameof(LocalSettings.ReleaseInterfaceWhenHidden), SyncCategory.General, s => s.ReleaseInterfaceWhenHidden, (s, v) => s.ReleaseInterfaceWhenHidden = v!),
        Scalar(nameof(LocalSettings.ShowMemoryUsageInTrayIcon), SyncCategory.General, s => s.ShowMemoryUsageInTrayIcon, (s, v) => s.ShowMemoryUsageInTrayIcon = v!),
        Scalar(nameof(LocalSettings.ColorTheme), SyncCategory.Appearance, s => s.ColorTheme, (s, v) => s.ColorTheme = v!),
        Scalar(nameof(LocalSettings.LightTheme), SyncCategory.Appearance, s => s.LightTheme, (s, v) => s.LightTheme = v!),
        Scalar(nameof(LocalSettings.FollowSystemTheme), SyncCategory.Appearance, s => s.FollowSystemTheme, (s, v) => s.FollowSystemTheme = v!),
        Scalar(nameof(LocalSettings.Profile), SyncCategory.Profiles, s => s.Profile, (s, v) => s.Profile = v!),
        Scalar(nameof(LocalSettings.ActiveCustomProfileId), SyncCategory.Profiles, s => s.ActiveCustomProfileId, (s, v) => s.ActiveCustomProfileId = v!),
        Scalar(nameof(LocalSettings.ShowBuiltInProfiles), SyncCategory.Profiles, s => s.ShowBuiltInProfiles, (s, v) => s.ShowBuiltInProfiles = v!),
        List(nameof(LocalSettings.CustomProfiles), SyncCategory.Profiles, s => s.CustomProfiles, (s, v) => s.CustomProfiles = v!, "customProfile:"),
        Scalar(nameof(LocalSettings.StableStateSuppressionMode), SyncCategory.Profiles, s => s.StableStateSuppressionMode, (s, v) => s.StableStateSuppressionMode = v!),
        Scalar(nameof(LocalSettings.ActiveCustomStableStateSuppressionProfileId), SyncCategory.Profiles, s => s.ActiveCustomStableStateSuppressionProfileId, (s, v) => s.ActiveCustomStableStateSuppressionProfileId = v!),
        Scalar(nameof(LocalSettings.ShowBuiltInStableStateSuppressionProfiles), SyncCategory.Profiles, s => s.ShowBuiltInStableStateSuppressionProfiles, (s, v) => s.ShowBuiltInStableStateSuppressionProfiles = v!),
        List(nameof(LocalSettings.CustomStableStateSuppressionProfiles), SyncCategory.Profiles, s => s.CustomStableStateSuppressionProfiles, (s, v) => s.CustomStableStateSuppressionProfiles = v!, "customStableStateSuppressionProfile:"),
        Scalar(nameof(LocalSettings.CustomStableStateSuppression), SyncCategory.Profiles, s => s.CustomStableStateSuppression, (s, v) => s.CustomStableStateSuppression = v!),
        Scalar(nameof(LocalSettings.AutoOptimization), SyncCategory.Profiles, s => s.AutoOptimization, (s, v) => s.AutoOptimization = v!),
        Scalar(nameof(LocalSettings.ScheduledOptimizationEnabled), SyncCategory.Profiles, s => s.ScheduledOptimizationEnabled, (s, v) => s.ScheduledOptimizationEnabled = v!),
        Scalar(nameof(LocalSettings.ScheduledOptimizationIntervalMinutes), SyncCategory.Profiles, s => s.ScheduledOptimizationIntervalMinutes, (s, v) => s.ScheduledOptimizationIntervalMinutes = v!),
        Scalar(nameof(LocalSettings.GlobalReclaimIntervalEnabled), SyncCategory.Profiles, s => s.GlobalReclaimIntervalEnabled, (s, v) => s.GlobalReclaimIntervalEnabled = v!),
        Scalar(nameof(LocalSettings.GlobalReclaimIntervalMinutes), SyncCategory.Profiles, s => s.GlobalReclaimIntervalMinutes, (s, v) => s.GlobalReclaimIntervalMinutes = v!),
        Scalar(nameof(LocalSettings.GlobalReclaimStartupDelayEnabled), SyncCategory.Profiles, s => s.GlobalReclaimStartupDelayEnabled, (s, v) => s.GlobalReclaimStartupDelayEnabled = v!),
        Scalar(nameof(LocalSettings.GlobalReclaimStartupDelayMinutes), SyncCategory.Profiles, s => s.GlobalReclaimStartupDelayMinutes, (s, v) => s.GlobalReclaimStartupDelayMinutes = v!),
        Scalar(nameof(LocalSettings.SystemCleanEnabled), SyncCategory.Profiles, s => s.SystemCleanEnabled, (s, v) => s.SystemCleanEnabled = v!),
        Scalar(nameof(LocalSettings.SystemCleanRules), SyncCategory.Profiles, s => s.SystemCleanRules, (s, v) => s.SystemCleanRules = v!),
        Scalar(nameof(LocalSettings.LongIdleOptimizationEnabled), SyncCategory.Profiles, s => s.LongIdleOptimizationEnabled, (s, v) => s.LongIdleOptimizationEnabled = v!),
        Scalar(nameof(LocalSettings.LongIdleOptimizationMinutes), SyncCategory.Profiles, s => s.LongIdleOptimizationMinutes, (s, v) => s.LongIdleOptimizationMinutes = v!),
        Scalar(nameof(LocalSettings.EnhancedSafety), SyncCategory.Profiles, s => s.EnhancedSafety, (s, v) => s.EnhancedSafety = v!),
        Scalar(nameof(LocalSettings.IgnoreMemoryPressureThreshold), SyncCategory.Profiles, s => s.IgnoreMemoryPressureThreshold, (s, v) => s.IgnoreMemoryPressureThreshold = v!),
        Scalar(nameof(LocalSettings.IntelligentCandidateSelection), SyncCategory.Profiles, s => s.IntelligentCandidateSelection, (s, v) => s.IntelligentCandidateSelection = v!),
        Scalar(nameof(LocalSettings.QuickCandidateSelection), SyncCategory.Profiles, s => s.QuickCandidateSelection, (s, v) => s.QuickCandidateSelection = v!),
        Scalar(nameof(LocalSettings.ProtectRelatedProcesses), SyncCategory.Profiles, s => s.ProtectRelatedProcesses, (s, v) => s.ProtectRelatedProcesses = v!),
        Scalar(nameof(LocalSettings.CandidateDisplayLimit), SyncCategory.Profiles, s => s.CandidateDisplayLimit, (s, v) => s.CandidateDisplayLimit = v!),
        List(nameof(LocalSettings.ApplicationOptimizationRules), SyncCategory.ApplicationRules, s => s.ApplicationOptimizationRules, (s, v) => s.ApplicationOptimizationRules = v!, "optimizationRule:"),
        List(nameof(LocalSettings.ApplicationProtectionRules), SyncCategory.Protection, s => s.ApplicationProtectionRules, (s, v) => s.ApplicationProtectionRules = v!, "protectionRule:"),
        List(nameof(LocalSettings.StableAnchorSettings), SyncCategory.Protection, s => s.StableAnchorSettings, (s, v) => s.StableAnchorSettings = v!, "stableAnchor:"),
        Scalar(nameof(LocalSettings.BackgroundMemoryCapEnabled), SyncCategory.MemoryCap, s => s.BackgroundMemoryCapEnabled, (s, v) => s.BackgroundMemoryCapEnabled = v!),
        Scalar(nameof(LocalSettings.SettingsVersion), null, s => s.SettingsVersion, (s, v) => s.SettingsVersion = v!),
        Scalar(nameof(LocalSettings.StartWithWindows), null, s => s.StartWithWindows, (s, v) => s.StartWithWindows = v!),
        Scalar(nameof(LocalSettings.SidebarCollapsed), null, s => s.SidebarCollapsed, (s, v) => s.SidebarCollapsed = v!),
        Scalar(nameof(LocalSettings.BenefitLearningSort), null, s => s.BenefitLearningSort, (s, v) => s.BenefitLearningSort = v!),
        Scalar(nameof(LocalSettings.SidebarWidth), null, s => s.SidebarWidth, (s, v) => s.SidebarWidth = v!),
        Scalar(nameof(LocalSettings.WindowWidth), null, s => s.WindowWidth, (s, v) => s.WindowWidth = v!),
        Scalar(nameof(LocalSettings.WindowHeight), null, s => s.WindowHeight, (s, v) => s.WindowHeight = v!),
        Scalar(nameof(LocalSettings.ManualFreezePromptSuppressed), null, s => s.ManualFreezePromptSuppressed, (s, v) => s.ManualFreezePromptSuppressed = v!),
        Scalar(nameof(LocalSettings.DiagnosticDataCollectionEnabled), null, s => s.DiagnosticDataCollectionEnabled, (s, v) => s.DiagnosticDataCollectionEnabled = v!),
        Scalar(nameof(LocalSettings.RuntimeProgressPersistenceEnabled), null, s => s.RuntimeProgressPersistenceEnabled, (s, v) => s.RuntimeProgressPersistenceEnabled = v!),
        Scalar(nameof(LocalSettings.UltimateRiskPromptSuppressed), null, s => s.UltimateRiskPromptSuppressed, (s, v) => s.UltimateRiskPromptSuppressed = v!),
        Scalar(nameof(LocalSettings.SelectedApplicationOptimizationPromptSuppressed), null, s => s.SelectedApplicationOptimizationPromptSuppressed, (s, v) => s.SelectedApplicationOptimizationPromptSuppressed = v!),
        Scalar(nameof(LocalSettings.ReboundProtectionWarningSuppressed), null, s => s.ReboundProtectionWarningSuppressed, (s, v) => s.ReboundProtectionWarningSuppressed = v!),
        Scalar(nameof(LocalSettings.UpdateFeedUrl), null, s => s.UpdateFeedUrl, (s, v) => s.UpdateFeedUrl = v!),
        Scalar(nameof(LocalSettings.UpdateDirectory), null, s => s.UpdateDirectory, (s, v) => s.UpdateDirectory = v!),
        Scalar(nameof(LocalSettings.UpdateCheckFrequency), null, s => s.UpdateCheckFrequency, (s, v) => s.UpdateCheckFrequency = v!),
        Scalar(nameof(LocalSettings.LastAutomaticUpdateCheckUtc), null, s => s.LastAutomaticUpdateCheckUtc, (s, v) => s.LastAutomaticUpdateCheckUtc = v!),
        Scalar(nameof(LocalSettings.SuppressedUpdateVersion), null, s => s.SuppressedUpdateVersion, (s, v) => s.SuppressedUpdateVersion = v!),
        Scalar(nameof(LocalSettings.UpdatePromptDeferredVersion), null, s => s.UpdatePromptDeferredVersion, (s, v) => s.UpdatePromptDeferredVersion = v!),
        Scalar(nameof(LocalSettings.UpdatePromptDeferredUtc), null, s => s.UpdatePromptDeferredUtc, (s, v) => s.UpdatePromptDeferredUtc = v!),
        // Derived by the existing protection normalization, never transferred independently.
        List(nameof(LocalSettings.ProtectedPaths), null, s => s.ProtectedPaths, (s, v) => s.ProtectedPaths = v!),
        Scalar(nameof(LocalSettings.FirstBootStableReviewBootUtcTicks), null, s => s.FirstBootStableReviewBootUtcTicks, (s, v) => s.FirstBootStableReviewBootUtcTicks = v!),
        List(nameof(LocalSettings.FirstBootStableReviewLaunches), null, s => s.FirstBootStableReviewLaunches, (s, v) => s.FirstBootStableReviewLaunches = v!),
        List(nameof(LocalSettings.HealthAcknowledgedIds), null, s => s.HealthAcknowledgedIds, (s, v) => s.HealthAcknowledgedIds = v!),
        List(nameof(LocalSettings.HealthSeenIds), null, s => s.HealthSeenIds, (s, v) => s.HealthSeenIds = v!),
        Scalar(nameof(LocalSettings.HealthSelfSince), null, s => s.HealthSelfSince, (s, v) => s.HealthSelfSince = v!)
    };

    private static SyncField Scalar<T>(string name, SyncCategory? category, Func<LocalSettings, T> get,
        Action<LocalSettings, T> set) => new(name, category)
    {
        Read = s => get(s), Write = (s, value) => set(s, (T)value!),
        TypeInfo = StorageJsonContext.Default.GetTypeInfo(typeof(T))!,
        ValueTypeInfo = StorageJsonContext.Default.GetTypeInfo(typeof(T))!
    };

    private static SyncField List<T>(string name, SyncCategory? category, Func<LocalSettings, List<T>?> get,
        Action<LocalSettings, List<T>?> set, string? prefix = null) => new(name, category, prefix)
    {
        Read = s => get(s), Write = (s, value) => set(s, (List<T>?)value), CreateList = () => new List<T>(),
        TypeInfo = StorageJsonContext.Default.GetTypeInfo(typeof(List<T>))!,
        ValueTypeInfo = StorageJsonContext.Default.GetTypeInfo(typeof(T))!
    };

    internal static bool ValidEnum(object value) => value switch
    {
        CloseButtonBehavior v => Enum.IsDefined(v),
        OptimizationProfile v => Enum.IsDefined(v),
        StableStateSuppressionMode v => Enum.IsDefined(v),
        SystemCleanItems v => (v & ~SystemCleanPolicy.All) == 0,
        _ => true
    };

    internal static SyncField? Find(string key) => Fields.FirstOrDefault(field => field.IsSynced &&
        (field.ItemPrefix is null
            ? key == "setting:" + field.PropertyName
            : key.StartsWith(field.ItemPrefix, StringComparison.Ordinal) && key.Length > field.ItemPrefix.Length));
}
