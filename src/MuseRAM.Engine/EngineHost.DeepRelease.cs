using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal IReadOnlyList<DeepReleaseCandidate> CreateDeepReleaseCandidates() =>
        BackgroundActivityTracker.CreateDeepReleaseCandidates(_families, _strictActivity, CurrentProtectionRules());
}
