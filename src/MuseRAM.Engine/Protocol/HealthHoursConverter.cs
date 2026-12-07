using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using MuseRAM.Core;

namespace MuseRAM.Engine.Protocol;

// A week of per-application hours must not enlarge every core snapshot or exceed the frame budget.
public sealed class HealthHoursConverter : JsonConverter<HealthHour[]>
{
    public override HealthHour[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var input = new MemoryStream(reader.GetBytesFromBase64(), writable: false);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            int count;
            while ((count = brotli.Read(buffer)) > 0)
            {
                if (output.Length + count > 64 * EngineMessageCodec.MaximumPayloadBytes)
                    throw new JsonException("Expanded health query is too large.");
                output.Write(buffer, 0, count);
            }
            return JsonSerializer.Deserialize(output.GetBuffer().AsSpan(0, (int)output.Length),
                HealthJsonContext.Default.HealthHourArray) ?? throw new JsonException("Missing health hours.");
        }
        catch (InvalidDataException exception) { throw new JsonException("Invalid compressed health query.", exception); }
    }

    public override void Write(Utf8JsonWriter writer, HealthHour[] value, JsonSerializerOptions options)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, HealthJsonContext.Default.HealthHourArray);
        if (json.Length > 64 * EngineMessageCodec.MaximumPayloadBytes) throw new JsonException("Expanded health query is too large.");
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)) brotli.Write(json);
        writer.WriteBase64StringValue(output.GetBuffer().AsSpan(0, (int)output.Length));
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(HealthHour[]))]
internal partial class HealthJsonContext : JsonSerializerContext;
