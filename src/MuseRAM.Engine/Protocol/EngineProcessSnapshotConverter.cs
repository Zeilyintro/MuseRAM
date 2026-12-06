using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

// Only process payloads are compressed; the envelope remains length-prefixed JSON.
// Source-generated JSON is preserved losslessly, including all Core init fields.
public sealed class EngineProcessSnapshotConverter : JsonConverter<EngineProcessSnapshot>
{
    public override EngineProcessSnapshot Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var bytes = reader.GetBytesFromBase64();
        using var input = new MemoryStream(bytes, writable: false);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            int count;
            while ((count = brotli.Read(buffer)) > 0)
            {
                if (output.Length + count > EngineMessageCodec.MaximumPayloadBytes)
                    throw new JsonException("Expanded process snapshot is too large.");
                output.Write(buffer, 0, count);
            }
            return JsonSerializer.Deserialize(output.GetBuffer().AsSpan(0, (int)output.Length),
                ProcessJsonContext.Default.EngineProcessSnapshot) ?? throw new JsonException("Missing process snapshot.");
        }
        catch (InvalidDataException exception) { throw new JsonException("Invalid compressed process snapshot.", exception); }
    }

    public override void Write(Utf8JsonWriter writer, EngineProcessSnapshot value, JsonSerializerOptions options)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, ProcessJsonContext.Default.EngineProcessSnapshot);
        if (json.Length > EngineMessageCodec.MaximumPayloadBytes) throw new JsonException("Expanded process snapshot is too large.");
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)) brotli.Write(json);
        writer.WriteBase64StringValue(output.GetBuffer().AsSpan(0, (int)output.Length));
    }
}

// Separate context deliberately excludes EngineProcessSnapshotConverter to avoid recursion.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, IgnoreReadOnlyProperties = true,
    Converters = new[] { typeof(ProcessSnapshotConverter) })]
[JsonSerializable(typeof(EngineProcessSnapshot))]
internal partial class ProcessJsonContext : JsonSerializerContext;
