using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MuseRAM.Core;

namespace MuseRAM.Engine;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(LocalSettings))]
[JsonSerializable(typeof(BenefitLearningDocument))]
[JsonSerializable(typeof(List<ApplicationBenefitLearningRecord>))]
[JsonSerializable(typeof(List<ApplicationStableLearningRecord>))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(ActivityHistoryDocument))]
[JsonSerializable(typeof(List<ActivityHistoryEntry>))]
[JsonSerializable(typeof(RuntimeProgressDocument))]
[JsonSerializable(typeof(ReboundHistoryDocument))]
[JsonSerializable(typeof(FrozenProcessIdentity[]))]
[JsonSerializable(typeof(PersistedMemoryCap[]))]
[JsonSerializable(typeof(SystemCleanHistory[]))]
[JsonSerializable(typeof(SystemCleanItems))]
[JsonSerializable(typeof(SystemCleanRules))]
[JsonSerializable(typeof(StableStateSuppressionSettings))]
[JsonSerializable(typeof(CustomStableStateSuppressionProfile[]))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(CandidatePlanCalibrationMetric))]
[JsonSerializable(typeof(SustainedReleaseCalibrationMetric))]
[JsonSerializable(typeof(ApplicationOutcomeCalibrationMetric))]
[JsonSerializable(typeof(StableStateObservationCalibrationMetric))]
[JsonSerializable(typeof(MonitoringCalibrationMetric))]
[JsonSerializable(typeof(CandidateTransitionCalibrationMetric))]
[JsonSerializable(typeof(ProcessIoCalibrationMetric))]
[JsonSerializable(typeof(ProcessCpuCalibrationMetric))]
[JsonSerializable(typeof(OptimizationProcessCalibrationMetric))]
[JsonSerializable(typeof(OptimizationRunCalibrationMetric))]
[JsonSerializable(typeof(ResponsivenessStallCalibrationMetric))]
[JsonSerializable(typeof(LargeMemoryOpportunityCalibrationMetric))]
[JsonSerializable(typeof(CalibrationMetricsStore.CalibrationMetricEnvelope))]
internal partial class StorageJsonContext : JsonSerializerContext
{
    internal static StorageJsonContext Indented { get; } = new(new JsonSerializerOptions { WriteIndented = true });
}
