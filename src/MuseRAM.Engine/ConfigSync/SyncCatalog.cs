namespace MuseRAM.Engine.ConfigSync;

public enum SyncCategory { General, Appearance, Profiles, ApplicationRules, Protection, MemoryCap }

public sealed record SyncField(string PropertyName, SyncCategory? Category, string? ItemPrefix = null)
{
    public bool IsSynced => Category.HasValue;
}

/// <summary>Explicit allowlist. Create on demand; no settings or reflection caches survive a sync.</summary>
public static class SyncCatalog
{
    public static IReadOnlyList<SyncField> Fields => new SyncField[]
    {
        new(nameof(LocalSettings.LanguageCode), SyncCategory.General),
        new(nameof(LocalSettings.CloseButtonBehavior), SyncCategory.General),
        new(nameof(LocalSettings.TrayClickOpensMainWindow), SyncCategory.General),
        new(nameof(LocalSettings.KeepInterfaceProcessWhenClosed), SyncCategory.General),
        new(nameof(LocalSettings.ReleaseInterfaceWhenHidden), SyncCategory.General),
        new(nameof(LocalSettings.ShowMemoryUsageInTrayIcon), SyncCategory.General),
        new(nameof(LocalSettings.ColorTheme), SyncCategory.Appearance),
        new(nameof(LocalSettings.LightTheme), SyncCategory.Appearance),
        new(nameof(LocalSettings.FollowSystemTheme), SyncCategory.Appearance),
        new(nameof(LocalSettings.Profile), SyncCategory.Profiles),
        new(nameof(LocalSettings.ActiveCustomProfileId), SyncCategory.Profiles),
        new(nameof(LocalSettings.ShowBuiltInProfiles), SyncCategory.Profiles),
        new(nameof(LocalSettings.CustomProfiles), SyncCategory.Profiles, "customProfile:"),
        new(nameof(LocalSettings.StableStateSuppressionMode), SyncCategory.Profiles),
        new(nameof(LocalSettings.ActiveCustomStableStateSuppressionProfileId), SyncCategory.Profiles),
        new(nameof(LocalSettings.ShowBuiltInStableStateSuppressionProfiles), SyncCategory.Profiles),
        new(nameof(LocalSettings.CustomStableStateSuppressionProfiles), SyncCategory.Profiles, "customStableStateSuppressionProfile:"),
        new(nameof(LocalSettings.CustomStableStateSuppression), SyncCategory.Profiles),
        new(nameof(LocalSettings.AutoOptimization), SyncCategory.Profiles),
        new(nameof(LocalSettings.ScheduledOptimizationEnabled), SyncCategory.Profiles),
        new(nameof(LocalSettings.ScheduledOptimizationIntervalMinutes), SyncCategory.Profiles),
        new(nameof(LocalSettings.GlobalReclaimIntervalEnabled), SyncCategory.Profiles),
        new(nameof(LocalSettings.GlobalReclaimIntervalMinutes), SyncCategory.Profiles),
        new(nameof(LocalSettings.GlobalReclaimStartupDelayEnabled), SyncCategory.Profiles),
        new(nameof(LocalSettings.GlobalReclaimStartupDelayMinutes), SyncCategory.Profiles),
        new(nameof(LocalSettings.LongIdleOptimizationEnabled), SyncCategory.Profiles),
        new(nameof(LocalSettings.LongIdleOptimizationMinutes), SyncCategory.Profiles),
        new(nameof(LocalSettings.EnhancedSafety), SyncCategory.Profiles),
        new(nameof(LocalSettings.IgnoreMemoryPressureThreshold), SyncCategory.Profiles),
        new(nameof(LocalSettings.IntelligentCandidateSelection), SyncCategory.Profiles),
        new(nameof(LocalSettings.QuickCandidateSelection), SyncCategory.Profiles),
        new(nameof(LocalSettings.ProtectRelatedProcesses), SyncCategory.Profiles),
        new(nameof(LocalSettings.CandidateDisplayLimit), SyncCategory.Profiles),
        new(nameof(LocalSettings.ApplicationOptimizationRules), SyncCategory.ApplicationRules, "optimizationRule:"),
        new(nameof(LocalSettings.ApplicationProtectionRules), SyncCategory.Protection, "protectionRule:"),
        new(nameof(LocalSettings.StableAnchorSettings), SyncCategory.Protection, "stableAnchor:"),
        new(nameof(LocalSettings.BackgroundMemoryCapEnabled), SyncCategory.MemoryCap),
        new(nameof(LocalSettings.SettingsVersion), null),
        new(nameof(LocalSettings.StartWithWindows), null),
        new(nameof(LocalSettings.SidebarCollapsed), null),
        new(nameof(LocalSettings.BenefitLearningSort), null),
        new(nameof(LocalSettings.SidebarWidth), null),
        new(nameof(LocalSettings.WindowWidth), null),
        new(nameof(LocalSettings.WindowHeight), null),
        new(nameof(LocalSettings.ManualFreezePromptSuppressed), null),
        new(nameof(LocalSettings.DiagnosticDataCollectionEnabled), null),
        new(nameof(LocalSettings.RuntimeProgressPersistenceEnabled), null),
        new(nameof(LocalSettings.UltimateRiskPromptSuppressed), null),
        new(nameof(LocalSettings.SelectedApplicationOptimizationPromptSuppressed), null),
        new(nameof(LocalSettings.ReboundProtectionWarningSuppressed), null),
        new(nameof(LocalSettings.UpdateFeedUrl), null),
        new(nameof(LocalSettings.UpdateDirectory), null),
        new(nameof(LocalSettings.UpdateCheckFrequency), null),
        new(nameof(LocalSettings.LastAutomaticUpdateCheckUtc), null),
        new(nameof(LocalSettings.SuppressedUpdateVersion), null),
        // Derived by the existing protection normalization, never transferred independently.
        new(nameof(LocalSettings.ProtectedPaths), null),
        new(nameof(LocalSettings.FirstBootStableReviewBootUtcTicks), null),
        new(nameof(LocalSettings.FirstBootStableReviewLaunches), null),
        new(nameof(LocalSettings.HealthAcknowledgedIds), null),
        new(nameof(LocalSettings.HealthSeenIds), null)
    };

    internal static SyncField? Find(string key) => Fields.FirstOrDefault(field => field.IsSynced &&
        (field.ItemPrefix is null
            ? key == "setting:" + field.PropertyName
            : key.StartsWith(field.ItemPrefix, StringComparison.Ordinal) && key.Length > field.ItemPrefix.Length));
}
