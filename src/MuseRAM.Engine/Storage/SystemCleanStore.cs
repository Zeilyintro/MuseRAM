using MuseRAM.Core;

namespace MuseRAM.Engine;

/// <summary>Last run and today's totals per clean item, so a restart neither forgets the result nor skips the waiting time.</summary>
internal sealed class SystemCleanStore(string? directory = null)
{
    private readonly string _path = Path.Combine(directory ?? AppDataPaths.RootDirectory, "system-clean.json");

    public SystemCleanHistory[] Load() =>
        File.Exists(_path)
            ? StreamingJson.Read<SystemCleanHistory[]>(_path, StorageJsonContext.Default.SystemCleanHistoryArray) ?? Array.Empty<SystemCleanHistory>()
            : Array.Empty<SystemCleanHistory>();

    public void Save(SystemCleanHistory[] records) =>
        StreamingJson.Write(_path, records, StorageJsonContext.Default.SystemCleanHistoryArray);

    public void Delete() => File.Delete(_path);
}
