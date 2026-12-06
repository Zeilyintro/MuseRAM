using System.Text.Json;
using MuseRAM.Core;

namespace MuseRAM.Engine;

internal sealed class FrozenProcessStore
{
    private readonly string _path;

    public FrozenProcessStore(string? directory = null)
    {
        _path = Path.Combine(directory ?? AppDataPaths.RootDirectory, "frozen-processes.json");
    }

    public bool Exists => File.Exists(_path);

    public FrozenProcessIdentity[] Load() =>
        File.Exists(_path)
            ? JsonSerializer.Deserialize<FrozenProcessIdentity[]>(File.ReadAllText(_path)) ?? Array.Empty<FrozenProcessIdentity>()
            : Array.Empty<FrozenProcessIdentity>();

    public void Save(FrozenProcessIdentity[] records)
    {
        if (records.Length == 0)
        {
            if (File.Exists(_path)) File.Delete(_path);
            return;
        }
        File.WriteAllText(_path, JsonSerializer.Serialize(records));
    }

    public void Delete() => File.Delete(_path);
}
