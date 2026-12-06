using MuseRAM.Core;

namespace MuseRAM.Engine;

// Held for callbacks from observation, foreground changes, user actions and shutdown.
// Callbacks keep their original thread; the host owns any UI dispatch.
public interface IEngineSubsystemHooks
{
    void AfterThaw(IReadOnlyList<ThawResult> results, bool announce);
    void KeepHealthSelfReading();
    MemoryComposition? ReadComposition();
    bool IsHealthWindowVisible { get; }
    void AfterHealthStored();
}
