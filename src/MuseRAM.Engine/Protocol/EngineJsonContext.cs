using System.Text.Json.Serialization;

namespace MuseRAM.Engine.Protocol;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(EngineMessage))]
[JsonSerializable(typeof(LocalSettings))]
internal partial class EngineJsonContext : JsonSerializerContext;
