using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed record EngineObservationOutcome(
    bool MemorySnapshotAvailable,
    IReadOnlyList<ApplicationOptimizationRule> ApplicationRules);
