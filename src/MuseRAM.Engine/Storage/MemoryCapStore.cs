using System.Text.Json;
using MuseRAM.Core;

namespace MuseRAM.Engine;

internal sealed class MemoryCapStore
{
    private readonly string _path;

    public MemoryCapStore(string? directory = null)
    {
        _path = Path.Combine(directory ?? AppDataPaths.RootDirectory, "memory-caps.json");
    }

    public bool Exists => File.Exists(_path);

    public PersistedMemoryCap[] Load() =>
        File.Exists(_path)
            ? StreamingJson.Read<PersistedMemoryCap[]>(_path, StorageJsonContext.Default.PersistedMemoryCapArray) ?? Array.Empty<PersistedMemoryCap>()
            : Array.Empty<PersistedMemoryCap>();

    public void Save(PersistedMemoryCap[] records)
    {
        if (records.Length == 0)
        {
            if (File.Exists(_path)) File.Delete(_path);
            return;
        }
        StreamingJson.Write(_path, records, StorageJsonContext.Default.PersistedMemoryCapArray);
    }

    public void Delete() => File.Delete(_path);
}

internal sealed record PersistedMemoryCap(int ProcessId, long StartTimeFileTimeUtc);
