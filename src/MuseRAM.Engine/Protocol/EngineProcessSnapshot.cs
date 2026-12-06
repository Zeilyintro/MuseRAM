using MuseRAM.Core;
using System.Text.Json.Serialization;

namespace MuseRAM.Engine.Protocol;

public sealed record ProcessSubscription(bool Processes = false, bool Preview = false, bool Evaluations = false, bool DeferPreviewRecording = false);

public sealed class EngineProcessSnapshot
{
    public long Revision { get; init; }
    public long ObservationRevision { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
    public LocalSettings? Settings { get; init; }
    public MemorySnapshot Memory { get; init; }
    public IReadOnlyList<ProcessFamilySnapshot> Families { get; init; } = Array.Empty<ProcessFamilySnapshot>();
    public IReadOnlyDictionary<string, BackgroundActivity> Activity { get; init; } = new Dictionary<string, BackgroundActivity>();
    public IReadOnlyDictionary<string, BackgroundActivity> StrictActivity { get; init; } = new Dictionary<string, BackgroundActivity>();
    public IReadOnlyDictionary<int, CandidateIdleReadiness> CandidateIdleReadiness { get; init; } = new Dictionary<int, CandidateIdleReadiness>();
    public OptimizationSettings? PreviewSettings { get; init; }
    public IReadOnlyList<CandidateEvaluation> Evaluations { get; init; } = Array.Empty<CandidateEvaluation>();
    public EnginePreviewSnapshot? Preview { get; init; }
    public Dictionary<string, EngineFamilyDisplay> Display { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, double> OutcomeMultipliers { get; init; } = new Dictionary<string, double>();
    public IReadOnlyList<EngineStableObservationDisplay> ObservationStatuses { get; init; } = Array.Empty<EngineStableObservationDisplay>();
    public Dictionary<string, DateTimeOffset> PendingObservationDeadlines { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, long> Caps { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record EngineFrozenDisplay(DateTimeOffset FrozenAt, long WorkingSetBeforeBytes);
public sealed record EngineBackoffDisplay(DateTimeOffset? BlockedUntil, bool LongTermObservation,
    bool ObservationPending, bool LongTermSawForeground);
public sealed class EngineFamilyDisplay
{
    public EngineRowDisplay Row { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineRowDisplay? Candidate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineRowDisplay? Pause { get; init; }
}
public sealed record EngineRowDisplay
{
    public string[] ComponentKeys { get; init; } = [];
    public IReadOnlyList<string> StableComponentKeys { get; init; } = Array.Empty<string>();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasLongTermStableReference { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PendingBenefit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PendingApplicationRule { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PendingGlobalReclaim { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NaturalStableObservation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NaturalStableSampleReview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NaturalStableReview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NaturalStableGrowthReview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NaturalStableProvisionalValidation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstBootAnchorExceeded { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineStableReviewDisplay? ReviewSchedule { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineFrozenDisplay? Frozen { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineBackoffDisplay? Backoff { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LearningSampleCount { get; init; }
}

// Process identities reference this snapshot's families; do not repeat full process graphs in plans.
public sealed record EnginePreviewCandidate(string FamilyKey, int[] FamilyProcessIds, int[] TargetProcessIds,
    double IdleConfidenceScore, long PotentialReleaseBytes, string Reason);
public sealed record EnginePreviewSnapshot(bool ShouldRun, string Decision, OptimizationPlanOutcome Outcome,
    EnginePreviewCandidate[] Candidates, IReadOnlyList<CandidateEvaluation> CandidateEvaluations)
{
    public static EnginePreviewSnapshot FromPlan(OptimizationPlan plan) => new(plan.ShouldRun, plan.Decision, plan.Outcome,
        plan.Candidates.Select(c => new EnginePreviewCandidate(c.Family.Key, c.Family.Processes.Select(p => p.ProcessId).ToArray(),
            c.TargetProcesses.Select(p => p.ProcessId).ToArray(), c.IdleConfidenceScore, c.PotentialReleaseBytes, c.Reason)).ToArray(), plan.CandidateEvaluations);

    public OptimizationPlan ToPlan(IReadOnlyList<ProcessFamilySnapshot> families)
    {
        var byKey = families.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
        return new(ShouldRun, Decision, Candidates.Select(c =>
        {
            var family = byKey[c.FamilyKey];
            var processes = family.Processes.ToDictionary(p => p.ProcessId);
            return new OptimizationCandidate(family with { Processes = c.FamilyProcessIds.Select(id => processes[id]).ToArray() },
                c.TargetProcessIds.Select(id => processes[id]).ToArray(), c.IdleConfidenceScore, c.PotentialReleaseBytes, c.Reason);
        }).ToArray(), Outcome) { CandidateEvaluations = CandidateEvaluations };
    }
}

// Only fields read by the row tooltip formatters cross this boundary.
public sealed record EngineStableObservationDisplay(
    IReadOnlyList<string> ComponentKeys, NaturalStableObservationOrigin Origin,
    DateTimeOffset StartedAt, DateTimeOffset Deadline, bool IsGrowthReview,
    long LatestWorkingSetBytes, int ObservationCount, bool LatestIsLowActivity,
    StableObservationPhase Phase, DateTimeOffset? ValidationDeadline,
    DateTimeOffset? ContinuousStableSince, long? ValidationUpperLimitBytes, bool RequiresFirstBootAnchorGate)
{
    public bool HasFiniteDeadline => Deadline != DateTimeOffset.MaxValue;
    public static EngineStableObservationDisplay FromStatus(NaturalStableObservationStatus s) => new(
        s.ComponentKeys, s.Origin, s.StartedAt, s.Deadline, s.IsGrowthReview, s.LatestWorkingSetBytes,
        s.ObservationCount, s.LatestIsLowActivity, s.Phase, s.ValidationDeadline,
        s.ContinuousStableSince, s.ValidationUpperLimitBytes, s.RequiresFirstBootAnchorGate);
}

public sealed record EngineStableReviewDisplay(DateTimeOffset NextReviewAt, int CompletedReviewCount,
    int InitialReviewTarget, int HighMigrationRecoveryCycleCount, int RequiredHighMigrationRecoveryCycles,
    bool AwaitingNewRecoveryCycle, bool IsSampleReview, int CurrentStableClusterSampleCount)
{
    public static EngineStableReviewDisplay? FromSchedule(NaturalStableReviewSchedule? s) => s is null ? null : new(
        s.NextReviewAt, s.CompletedReviewCount, s.InitialReviewTarget, s.HighMigrationRecoveryCycleCount,
        s.RequiredHighMigrationRecoveryCycles, s.AwaitingNewRecoveryCycle, s.IsSampleReview, s.CurrentStableClusterSampleCount);
}
