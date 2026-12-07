using System.Text.Json.Serialization;

namespace MuseRAM.Engine;

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(UpdateFeedClient.UpdateManifest))]
internal partial class UpdateJsonContext : JsonSerializerContext;
