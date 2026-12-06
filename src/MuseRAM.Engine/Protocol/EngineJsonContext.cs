using System.Text.Json.Serialization;

namespace MuseRAM.Engine.Protocol;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, IgnoreReadOnlyProperties = true,
    Converters = new[] { typeof(ProcessSnapshotConverter), typeof(EngineProcessSnapshotConverter) })]
[JsonSerializable(typeof(EngineMessage))]
[JsonSerializable(typeof(LocalSettings))]
internal partial class EngineJsonContext : JsonSerializerContext;
