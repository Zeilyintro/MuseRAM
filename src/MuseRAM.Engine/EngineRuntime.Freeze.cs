using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    public EngineFreezeResult CheckFreeze(EngineApplicationIdentity identity) => IsBusy || _shutdownRequested
        ? new(FreezeRefusal.None, Busy: true) : _engine.CheckFreeze(identity);
    public EngineFreezeResult Freeze(EngineApplicationIdentity identity) => IsBusy || _shutdownRequested
        ? new(FreezeRefusal.None, Busy: true) : _engine.Freeze(identity);
    public EngineRunResult Thaw(EngineApplicationIdentity identity)
    {
        if (IsBusy || _shutdownRequested) return new(EngineRunResultCode.Busy);
        _engine.Thaw(identity);
        return new(EngineRunResultCode.Completed);
    }
    public EngineRunResult ThawAll()
    {
        if (IsBusy || _shutdownRequested) return new(EngineRunResultCode.Busy);
        _engine.ThawAllFromUser();
        return new(EngineRunResultCode.Completed);
    }
}
