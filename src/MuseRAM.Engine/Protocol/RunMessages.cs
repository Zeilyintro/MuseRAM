using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

public enum EngineRunResultCode
{
    Completed, Busy, NeedsForegroundConfirmation, NoCandidates, NoTargets,
    SnapshotUnavailable, TargetGone, ForegroundBlocked, Failed
}

// Identity only. Paths are executable identities, never a client supplied process snapshot.
public sealed record OptimizationTargetIdentity(
    string FamilyKey, string DisplayName, string? ExecutablePath = null,
    string[]? ProtectedExecutablePaths = null);
public sealed record OptimizeCommand(OptimizationTargetIdentity? Target = null, bool ForegroundConfirmed = false);
public sealed record EnginePlanSummary(OptimizationPlanOutcome Outcome, int CandidateCount,
    CandidateExclusionReason[] ExclusionReasons)
{
    internal static EnginePlanSummary From(OptimizationPlan plan) => new(plan.Outcome, plan.Candidates.Count,
        plan.CandidateEvaluations.SelectMany(item => item.ExclusionReasons).Distinct().ToArray());
}
public sealed record EngineRunResult(EngineRunResultCode Code, OptimizationTargetIdentity? Target = null,
    string? TargetDisplayName = null, EnginePlanSummary? Plan = null);

public enum EngineArgumentKind { Text, Int64, Double, Bytes, SignedBytes, ResourceKey }
public sealed record EngineTextArgument(EngineArgumentKind Kind, string? Text = null, long Int64 = 0, double Double = 0)
{
    internal static EngineTextArgument From(object? value) => value switch
    {
        string text => new(EngineArgumentKind.Text, text),
        int number => new(EngineArgumentKind.Int64, Int64: number),
        long number => new(EngineArgumentKind.Int64, Int64: number),
        double number => new(EngineArgumentKind.Double, Double: number),
        null => new(EngineArgumentKind.Text),
        _ => throw new ArgumentException("Unsupported engine text argument.", nameof(value))
    };

    public object? Format(Func<string, string> text) => Kind switch
    {
        EngineArgumentKind.Text => Text,
        EngineArgumentKind.Int64 => Int64,
        EngineArgumentKind.Double => Double,
        EngineArgumentKind.Bytes => DisplayFormat.Bytes(Int64),
        EngineArgumentKind.SignedBytes => DisplayFormat.SignedBytes(Int64),
        EngineArgumentKind.ResourceKey => text(Text ?? string.Empty),
        _ => throw new ArgumentOutOfRangeException(nameof(Kind))
    };
}
