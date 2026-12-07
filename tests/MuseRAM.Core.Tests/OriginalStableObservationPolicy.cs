using MuseRAM.Core;
namespace MuseRAM.Core.Tests;
internal static class OriginalStableObservationPolicy
{
    public const int NaturalStableStateModelVersion = 3;

    public static ApplicationStableLearningRecord? ActiveStableRecord(
        ProcessFamilySnapshot family,
        IReadOnlyList<ProcessFamilySnapshot> families,
        IEnumerable<ApplicationStableLearningRecord> records,
        OptimizationSettings optimizationSettings,
        ProtectionRules protection)
    {
        var protectionContext = protection.CreateContext(families.SelectMany(item => item.Processes));
        var familyRecords = records
            .Where(record => string.Equals(record.FamilyKey, family.Key, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var componentKeys = ResolveCurrentScopeComponentKeys(
            family, optimizationSettings, protection, protectionContext, familyRecords);
        if (componentKeys.Length == 0) return null;
        var scopeKey = ApplicationStableScopeIdentity.For(family.Key, componentKeys);
        return familyRecords
            .Where(record => string.Equals(ApplicationStableScopeIdentity.For(record), scopeKey,
                StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(record => record.StableLastObservedAt)
            .FirstOrDefault();
    }

    public static long? StableReferenceBytes(
        ApplicationStableLearningRecord record,
        int maximumSamples = StableWorkingSetLearningPolicy.DefaultRecentSamples) =>
        StableAnchorLearningPolicy.EffectiveAnchorBytes(record, maximumSamples);

    public static StableStateSuppressionMode ResolveMode(
        OptimizationProfile baseProfile,
        StableStateSuppressionMode configuredMode)
    {
        if (configuredMode != StableStateSuppressionMode.FollowBaseProfile)
            return configuredMode;

        return baseProfile switch
        {
            OptimizationProfile.Lite => StableStateSuppressionMode.ReduceRepeatedOptimization,
            OptimizationProfile.Turbo => StableStateSuppressionMode.Balanced,
            OptimizationProfile.Ultimate => StableStateSuppressionMode.FasterReevaluation,
            _ => StableStateSuppressionMode.Balanced
        };
    }

    public static long? TryGetSuppressionLimit(
        ApplicationStableLearningRecord record,
        StableStateSuppressionSettings settings,
        DateTimeOffset now)
    {
        settings = settings.Normalize();
        var learnedFloor = StableAnchorLearningPolicy.EffectiveAnchorBytes(
            record,
            settings.MaximumStableSamplePool);
        var hasAnchorMetadata = (record.StableSamples ?? Array.Empty<ApplicationStableSample>()).Count > 0;
        if (!learnedFloor.HasValue ||
            hasAnchorMetadata && (record.AnchorGeneration <= 0 ||
                                  record.AnchorGenerationBaselineBytes <= 0) ||
            StableAnchorLearningPolicy.AcceptedSampleCount(
                record,
                settings.MaximumStableSamplePool) < settings.MinimumSamples ||
            learnedFloor.Value > settings.MaximumStableWorkingSetBytes ||
            record.StableLastObservedAt is not { } stableLastObservedAt ||
            now - stableLastObservedAt >= settings.MaximumRecordAge)
        {
            return null;
        }
        var growthMargin = Math.Max(
            settings.AbsoluteGrowthMarginBytes,
            (long)Math.Round(learnedFloor.Value * settings.RelativeGrowthMargin));
        var dynamicLimit = learnedFloor.Value > long.MaxValue - growthMargin
            ? long.MaxValue
            : learnedFloor.Value + growthMargin;
        return Math.Min(dynamicLimit, settings.MaximumStableWorkingSetBytes);
    }

    public static IReadOnlySet<string> SuppressedComponentKeys(
        IReadOnlyList<ProcessFamilySnapshot> families,
        IEnumerable<ApplicationStableLearningRecord> familyStableRecords,
        OptimizationSettings optimizationSettings,
        ProtectionRules protection,
        StableStateSuppressionSettings? settings,
        DateTimeOffset now,
        IEnumerable<ApplicationStableCandidateStatus>? runtimeCandidates = null,
        IEnumerable<ApplicationStableAnchorSetting>? anchorSettings = null)
    {
        if (settings is null)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var stableRecords = familyStableRecords.ToArray();
        var recordsByScope = stableRecords
            .GroupBy(ApplicationStableScopeIdentity.For, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(record => record.StableLastObservedAt).First(),
                StringComparer.OrdinalIgnoreCase);
        var protectionContext = protection.CreateContext(families.SelectMany(family => family.Processes));
        var runtimeByScope = (runtimeCandidates ?? Array.Empty<ApplicationStableCandidateStatus>())
            .Where(candidate => candidate.State == ApplicationStableCandidateState.Converged)
            .GroupBy(candidate => candidate.ComponentKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(candidate => candidate.LastObservedAt).First(),
                StringComparer.OrdinalIgnoreCase);
        var fixedAnchorsByScope = (anchorSettings ?? Array.Empty<ApplicationStableAnchorSetting>())
            .Where(anchor => anchor.Mode == StableAnchorMode.Fixed &&
                             anchor.FixedAnchorBytes > 0 &&
                             !string.IsNullOrWhiteSpace(anchor.ScopeKey))
            .GroupBy(anchor => anchor.ScopeKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var family in families)
        {
            var currentComponentKeys = ResolveCurrentScopeComponentKeys(
                family,
                optimizationSettings,
                protection,
                protectionContext,
                stableRecords.Where(record => string.Equals(
                    record.FamilyKey, family.Key, StringComparison.OrdinalIgnoreCase)));
            if (currentComponentKeys.Length == 0) continue;
            var components = ApplicationComponentIdentity.GroupProcesses(family);
            var scopeKey = ApplicationStableScopeIdentity.For(family.Key, currentComponentKeys);
            var currentWorkingSet = currentComponentKeys.Aggregate(0L, (total, key) =>
            {
                var componentBytes = components[key].Sum(process => Math.Max(0, process.WorkingSetBytes));
                return componentBytes > long.MaxValue - total ? long.MaxValue : total + componentBytes;
            });
            var fixedAnchor = fixedAnchorsByScope.GetValueOrDefault(scopeKey);
            var fixedAnchorSupported = fixedAnchor is not null &&
                fixedAnchor.FixedAnchorBytes <= settings.MaximumStableWorkingSetBytes &&
                recordsByScope.TryGetValue(scopeKey, out var anchorRecord) &&
                anchorRecord.StableLastObservedAt is { } anchorObservedAt &&
                now - anchorObservedAt < settings.MaximumRecordAge &&
                StableAnchorLearningPolicy.AcceptedSampleCount(
                    anchorRecord,
                    settings.MaximumStableSamplePool) >= settings.MinimumSamples;
            var persistedLimit = fixedAnchorSupported
                ? CalculateSuppressionLimit(fixedAnchor!.FixedAnchorBytes, settings)
                : recordsByScope.TryGetValue(scopeKey, out var record)
                    ? TryGetSuppressionLimit(record, settings, now)
                    : null;
            var launchSignature = NaturalStableLaunchSignature(currentComponentKeys, components);
            long? runtimeLimit = !fixedAnchorSupported &&
                                 runtimeByScope.TryGetValue(scopeKey, out var runtime) &&
                                 runtime.CandidateBytes <= settings.MaximumStableWorkingSetBytes &&
                                 string.Equals(runtime.LaunchSignature, launchSignature, StringComparison.Ordinal)
                ? CalculateSuppressionLimit(runtime.CandidateBytes, settings)
                : null;
            // A persisted or fixed anchor is the user-visible suppression contract.
            // The current-launch runtime anchor is only a fallback while no eligible
            // persisted limit exists; it must not silently widen the displayed limit.
            var limit = persistedLimit ?? runtimeLimit;
            if (!limit.HasValue || currentWorkingSet > limit.Value) continue;
            foreach (var component in currentComponentKeys)
            {
                result.Add(component);
            }
        }
        return result;
    }

    public static IReadOnlyList<NaturalStableStateSnapshot> NaturalStableStateSnapshots(
        IReadOnlyList<ProcessFamilySnapshot> families,
        OptimizationSettings optimizationSettings,
        ProtectionRules protection,
        IReadOnlyDictionary<int, CandidateIdleReadiness> candidateIdleReadiness,
        IEnumerable<ApplicationStableLearningRecord>? stableRecords = null,
        IEnumerable<NaturalStableScopeRequest>? recoveryScopes = null)
    {
        var protectionContext = protection.CreateContext(families.SelectMany(family => family.Processes));
        var records = (stableRecords ?? Array.Empty<ApplicationStableLearningRecord>()).ToArray();
        var requestedScopes = (recoveryScopes ?? Array.Empty<NaturalStableScopeRequest>()).ToArray();
        var snapshots = new List<NaturalStableStateSnapshot>();
        foreach (var family in families)
        {
            var familyRequests = requestedScopes
                .Where(request => string.Equals(request.FamilyKey, family.Key, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(request => request.StartedAt)
                .ToArray();
            var familyRecords = records
                .Where(record => string.Equals(record.FamilyKey, family.Key, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var currentScopeComponentKeys = ResolveCurrentScopeComponentKeys(
                family, optimizationSettings, protection, protectionContext, familyRecords);
            var components = ApplicationComponentIdentity.GroupProcesses(family);
            var runningRequests = familyRequests
                .Where(request => ScopeComponentsAreRunning(
                    family, request.ComponentKeys, protection, protectionContext))
                .GroupBy(request => ApplicationStableScopeIdentity.For(
                    family.Key, request.ComponentKeys), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.OrderByDescending(request => request.StartedAt).First())
                .ToArray();
            var currentScopeKey = currentScopeComponentKeys.Length == 0
                ? string.Empty
                : ApplicationStableScopeIdentity.For(family.Key, currentScopeComponentKeys);
            var currentRecoveryRequest = runningRequests.FirstOrDefault(request => string.Equals(
                ApplicationStableScopeIdentity.For(family.Key, request.ComponentKeys),
                currentScopeKey,
                StringComparison.OrdinalIgnoreCase));
            var scopes = new List<(IReadOnlyList<string> ComponentKeys, NaturalStableScopeRequest? Request)>();
            if (currentScopeComponentKeys.Length > 0 &&
                (currentRecoveryRequest is not null || runningRequests.Length == 0))
            {
                scopes.Add((currentScopeComponentKeys, currentRecoveryRequest));
            }
            scopes.AddRange(runningRequests
                .Where(request => !string.Equals(
                    ApplicationStableScopeIdentity.For(family.Key, request.ComponentKeys),
                    currentScopeKey,
                    StringComparison.OrdinalIgnoreCase))
                .Select(request => (
                    (IReadOnlyList<string>)request.ComponentKeys
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                        .ToArray(),
                    (NaturalStableScopeRequest?)request)));

            foreach (var (componentKeys, recoveryRequest) in scopes)
            {
                var processes = componentKeys.SelectMany(key => components[key]).ToArray();
                var launchSignature = NaturalStableLaunchSignature(componentKeys, components);
                var workingSet = SumWorkingSet(processes);
                var familyScopeComponentKeys = recoveryRequest is null
                    ? componentKeys
                    : componentKeys
                        .Concat(currentScopeComponentKeys)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                var familyScopeProcesses = familyScopeComponentKeys
                    .SelectMany(key => components[key])
                    .ToArray();
                snapshots.Add(new NaturalStableStateSnapshot(
                    family.Key,
                    ApplicationStableScopeIdentity.For(family.Key, componentKeys),
                    componentKeys,
                    launchSignature,
                    workingSet,
                    processes.Any(process => process.IsForeground),
                    ScopeHasReliableLowActivity(processes, candidateIdleReadiness))
                {
                    RecoveryStartedAt = recoveryRequest?.StartedAt,
                    RecoveryDeadline = recoveryRequest?.Deadline,
                    RecoveryOrigin = recoveryRequest?.Origin ?? NaturalStableObservationOrigin.Unknown,
                    FamilyScopeKey = ApplicationStableScopeIdentity.For(family.Key, familyScopeComponentKeys),
                    FamilyScopeComponentKeys = familyScopeComponentKeys,
                    FamilyScopeLaunchSignature = NaturalStableLaunchSignature(familyScopeComponentKeys, components),
                    FamilyScopeWorkingSetBytes = SumWorkingSet(familyScopeProcesses),
                    FamilyScopeIsForeground = familyScopeProcesses.Any(process => process.IsForeground)
                });
            }
        }
        return snapshots;
    }

    private static long SumWorkingSet(IEnumerable<ProcessSnapshot> processes) =>
        processes.Aggregate(0L, (total, process) =>
        {
            var bytes = Math.Max(0, process.WorkingSetBytes);
            return bytes > long.MaxValue - total ? long.MaxValue : total + bytes;
        });

    private static bool ScopeHasReliableLowActivity(
        IReadOnlyList<ProcessSnapshot> processes,
        IReadOnlyDictionary<int, CandidateIdleReadiness> readinessByProcess)
    {
        if (processes.Count == 0 || processes.Any(process => process.IsForeground)) return false;
        var totalWorkingSet = processes.Sum(process => Math.Max(0, process.WorkingSetBytes));
        var nonIdleWorkingSet = processes
            .Where(process => !readinessByProcess.TryGetValue(process.ProcessId, out var readiness) ||
                              !readiness.IsReady)
            .Sum(process => Math.Max(0, process.WorkingSetBytes));
        var tolerance = Math.Max(
            24L * 1024 * 1024,
            (long)Math.Round(totalWorkingSet * 0.10d));
        return processes.Any(process =>
                   readinessByProcess.TryGetValue(process.ProcessId, out var readiness) &&
                   readiness.IsReady) &&
               nonIdleWorkingSet <= tolerance;
    }

    public static long CalculateSuppressionLimit(long referenceBytes, StableStateSuppressionSettings settings)
    {
        settings = settings.Normalize();
        var reference = Math.Max(0, referenceBytes);
        var growthMargin = Math.Max(
            settings.AbsoluteGrowthMarginBytes,
            (long)Math.Round(reference * settings.RelativeGrowthMargin));
        var dynamicLimit = reference > long.MaxValue - growthMargin ? long.MaxValue : reference + growthMargin;
        return Math.Min(dynamicLimit, settings.MaximumStableWorkingSetBytes);
    }

    private static string[] ResolveCurrentScopeComponentKeys(
        ProcessFamilySnapshot family,
        OptimizationSettings optimizationSettings,
        ProtectionRules protection,
        ProtectionContext protectionContext,
        IEnumerable<ApplicationStableLearningRecord>? records = null)
    {
        var unprotected = protection.FilterUnprotectedProcesses(family, protectionContext);
        if (unprotected is null) return Array.Empty<string>();
        var runningComponents = ApplicationComponentIdentity.GroupProcesses(family with
        {
            Processes = unprotected.Processes
                .Where(process => process.ProcessId != Environment.ProcessId &&
                                  !SystemProcessPolicy.IsAlwaysExcluded(process.Name, process.ExecutablePath))
                .ToArray()
        });
        var structurallyEligible = unprotected.Processes
            .Where(process =>
                process.ProcessId != Environment.ProcessId &&
                !SystemProcessPolicy.IsAlwaysExcluded(process.Name, process.ExecutablePath) &&
                process.WorkingSetBytes >= optimizationSettings.MinimumProcessWorkingSetBytes)
            .ToArray();
        var eligibleKeys = structurallyEligible.Sum(process => Math.Max(0, process.WorkingSetBytes)) <
                           optimizationSettings.MinimumFamilyWorkingSetBytes
            ? Array.Empty<string>()
            : ApplicationComponentIdentity.GroupProcesses(family with { Processes = structurallyEligible }).Keys
                .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        var compatibleRecord = (records ?? Array.Empty<ApplicationStableLearningRecord>())
            .Where(record => record.ComponentKeys.Count > 0 &&
                             record.ComponentKeys.All(runningComponents.ContainsKey) &&
                             eligibleKeys.All(key => record.ComponentKeys.Contains(key, StringComparer.OrdinalIgnoreCase)))
            .OrderByDescending(record => record.StableLastObservedAt)
            .FirstOrDefault();
        return compatibleRecord is null
            ? eligibleKeys
            : compatibleRecord.ComponentKeys
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool ScopeComponentsAreRunning(
        ProcessFamilySnapshot family,
        IReadOnlyList<string> componentKeys,
        ProtectionRules protection,
        ProtectionContext protectionContext)
    {
        if (componentKeys.Count == 0) return false;
        var unprotected = protection.FilterUnprotectedProcesses(family, protectionContext);
        if (unprotected is null) return false;
        var running = ApplicationComponentIdentity.GroupProcesses(unprotected);
        return componentKeys.All(running.ContainsKey);
    }

    private static string NaturalStableLaunchSignature(
        IEnumerable<string> componentKeys,
        IReadOnlyDictionary<string, ProcessSnapshot[]> components)
    {
        var parts = componentKeys
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .Select(key => components[key]
                .Where(process => process.StartTimeFileTimeUtc is > 0)
                .Select(process => process.StartTimeFileTimeUtc!.Value)
                .DefaultIfEmpty()
                .Min() is var startedAt && startedAt > 0
                    ? $"{key}@{startedAt}"
                    : string.Empty)
            .ToArray();
        return parts.Length > 0 && parts.All(value => value.Length > 0)
            ? string.Join('|', parts)
            : string.Empty;
    }

    public static string CurrentNaturalStableLaunchSignature(
        ProcessFamilySnapshot family,
        IEnumerable<string> componentKeys)
    {
        var keys = componentKeys
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var components = ApplicationComponentIdentity.GroupProcesses(family);
        return keys.Length > 0 && keys.All(components.ContainsKey)
            ? NaturalStableLaunchSignature(keys, components)
            : string.Empty;
    }
}
