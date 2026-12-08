using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    internal event Action<EngineSnapshotReason>? CoreSnapshotChanged;
    internal MemorySnapshot ProtocolMemory { get; private set; }
    internal DateTimeOffset MemorySampledAt { get; private set; }
    internal string? StartupRegistrationError { get; set; }
    internal UpdateAsset? AvailableUpdate { get; set; }
    private long _settingsCommandRevision;
    public long SettingsRevision => _settingsStore.WriteRevision + _settingsCommandRevision;

    internal void RecordProtocolMemory(MemorySnapshot memory)
    {
        ProtocolMemory = memory;
        MemorySampledAt = DateTimeOffset.Now;
    }

    internal void EnsureProtocolMemory()
    {
        if (MemorySampledAt == default && _memoryStatus.TryGetSnapshot(out var memory))
            RecordProtocolMemory(memory);
    }

    internal void NotifyCoreSnapshot(EngineSnapshotReason reason) => CoreSnapshotChanged?.Invoke(reason);
}
