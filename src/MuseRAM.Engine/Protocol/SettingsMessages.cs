using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

public enum SettingsEffectKind
{
    ResetScheduledOptimizationAnchor,
    ResetGlobalReclaimIntervalAnchor,
    RecomputeGlobalReclaimStartupDelay,
    ResetLongIdleEvaluation,
    LiftBackgroundMemoryCaps,
    ResetRuleExecution,
    ResetRuleTargetExecution,
    UpdateMonitoringInterval,
    DiagnosticCollectionChanged,
    RuntimeProgressPersistenceChanged
}

public sealed record SettingsEffect(SettingsEffectKind Kind, string? RuleId = null,
    ApplicationOptimizationRule? Rule = null, ApplicationOptimizationRuleTarget? Target = null);
public sealed record UpdateSettingsCommand(long BaseRevision, JsonObject Patch, SettingsEffect[] Effects);
public sealed record ReplaceSettingsCommand(LocalSettings Settings, string? ImportBackupPath = null);
public enum SettingsResultCode { Success, PersistenceFailed, RegistrationFailed, CompensationFailed, InvalidRequest }
public sealed record SettingsCommandResult(SettingsResultCode Code, long Revision, LocalSettings? Settings = null,
    string? Error = null, string? RegistrationError = null, string? PersistenceError = null,
    string? CompensationError = null, bool AppliedToNewerRevision = false, bool WriteAvailable = false);

public sealed record LongIdleStatusResult(AwayOptimizationEvaluation Evaluation, int Minutes, double InputIdleMinutes,
    double CooldownRemainingSeconds);
