using System.Text.Json.Serialization;

using MuseRAM.Engine.ConfigSync;

namespace MuseRAM.Engine;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true, UseStringEnumConverter = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(SyncDocument))]
[JsonSerializable(typeof(SyncState))]
internal partial class SyncJsonContext : JsonSerializerContext;
