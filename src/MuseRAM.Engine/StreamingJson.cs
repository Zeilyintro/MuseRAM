using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Buffers;

namespace MuseRAM.Engine;

internal static class StreamingJson
{
    internal static void Write<T>(string path, T value, JsonTypeInfo<T> info)
    {
        // Match the old string serializer's failure boundary: invalid values must
        // fail before the temporary/direct destination is opened or truncated.
        Write(Stream.Null, value, info);
        using var stream = File.Create(path);
        Write(stream, value, info);
    }

    internal static void Write<T>(Stream stream, T value, JsonTypeInfo<T> info)
    {
        var options = info.Options;
        using var writer = new Utf8JsonWriter(new StreamBuffer(stream), new JsonWriterOptions
        {
            Indented = options.WriteIndented, Encoder = options.Encoder,
            IndentCharacter = options.IndentCharacter, IndentSize = options.IndentSize,
            NewLine = options.NewLine, MaxDepth = options.MaxDepth
        });
        JsonSerializer.Serialize(writer, value, info);
        writer.Flush();
    }

    internal static void Write(Stream stream, object? value, JsonTypeInfo info)
    {
        var options = info.Options;
        using var writer = new Utf8JsonWriter(new StreamBuffer(stream), new JsonWriterOptions
        {
            Indented = options.WriteIndented, Encoder = options.Encoder,
            IndentCharacter = options.IndentCharacter, IndentSize = options.IndentSize,
            NewLine = options.NewLine, MaxDepth = options.MaxDepth
        });
        JsonSerializer.Serialize(writer, value, info);
        writer.Flush();
    }

    // Utf8JsonWriter's Stream overload can still grow a pooled buffer while a
    // synchronous converter writes a whole object. Drain on every Advance instead.
    private sealed class StreamBuffer(Stream stream) : IBufferWriter<byte>
    {
        private byte[] _buffer = new byte[16384];
        public void Advance(int count) => stream.Write(_buffer.AsSpan(0, count));
        public Memory<byte> GetMemory(int sizeHint = 0) { Ensure(sizeHint); return _buffer; }
        public Span<byte> GetSpan(int sizeHint = 0) { Ensure(sizeHint); return _buffer; }
        private void Ensure(int sizeHint)
        {
            if (sizeHint > _buffer.Length) _buffer = new byte[sizeHint];
        }
    }

    internal static T? Read<T>(string path, JsonTypeInfo<T> info)
    {
        using var stream = OpenRead(path);
        return JsonSerializer.Deserialize(stream, info);
    }

    internal static Stream OpenRead(string path)
    {
        var file = File.OpenRead(path);
        try
        {
            // File.ReadAllText accepted BOM-detected UTF-16/32 and replaced invalid
            // input characters. Preserve that decoding without the complete string.
            Encoding encoding;
            using (var reader = new StreamReader(file, Encoding.UTF8, true, leaveOpen: true))
            {
                reader.Peek();
                encoding = reader.CurrentEncoding;
            }
            file.Position = 0;
            Span<byte> prefix = stackalloc byte[4];
            var count = file.Read(prefix);
            var preamble = encoding.Preamble;
            file.Position = count >= preamble.Length && prefix[..preamble.Length].SequenceEqual(preamble)
                ? preamble.Length : 0;
            return Encoding.CreateTranscodingStream(file, encoding, Encoding.UTF8);
        }
        catch { file.Dispose(); throw; }
    }

    internal static List<T> ReadArray<T>(JsonArray array, JsonTypeInfo<T> info) =>
        array.Select(item => item.Deserialize(info)!).ToList();

    internal static LocalSettings? ReadSettings(JsonObject root, JsonSerializerOptions options)
    {
        // Retain the generated property setters and converters, without serializing
        // the complete migrated DOM back into an ArrayPool buffer.
        var info = (JsonTypeInfo<LocalSettings>)options.GetTypeInfo(typeof(LocalSettings));
        var settings = info.CreateObject!();
        foreach (var property in info.Properties)
        {
            if (property.Set is null || !root.TryGetPropertyValue(property.Name, out var node)) continue;
            var type = options.GetTypeInfo(property.PropertyType);
            object? value;
            if (node is JsonArray array && type.Kind == JsonTypeInfoKind.Enumerable && type.CreateObject?.Invoke() is System.Collections.IList list)
            {
                var elementType = options.GetTypeInfo(property.PropertyType.GetGenericArguments()[0]);
                foreach (var child in array) list.Add(child.Deserialize(elementType));
                value = list;
            }
            else value = node.Deserialize(type);
            property.Set(settings, value);
        }
        return settings;
    }

    internal static JsonObject SettingsNode(LocalSettings settings, JsonSerializerOptions options)
    {
        var root = new JsonObject();
        foreach (var property in options.GetTypeInfo(typeof(LocalSettings)).Properties)
        {
            if (property.Get is null) continue;
            if (options.IgnoreReadOnlyProperties && property.Set is null) continue;
            var value = property.Get(settings);
            if (property.ShouldSerialize is not null && !property.ShouldSerialize(settings, value)) continue;
            if (value is System.Collections.IList list)
            {
                var array = new JsonArray();
                var elementType = options.GetTypeInfo(property.PropertyType.GetGenericArguments()[0]);
                foreach (var child in list) array.Add(JsonSerializer.SerializeToNode(child, elementType));
                root[property.Name] = array;
            }
            else root[property.Name] = JsonSerializer.SerializeToNode(value, options.GetTypeInfo(property.PropertyType));
        }
        return root;
    }

    // JsonNode.Parse(Stream) buffers the complete document in ArrayPool. Build the
    // same DOM one token at a time; only an individual long token can grow this buffer.
    internal static JsonNode? ReadNode(string path)
    {
        using var text = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var chars = new char[4096];
        var encoder = Encoding.UTF8.GetEncoder();
        var buffer = new byte[16384];
        var count = 0;
        var state = new JsonReaderState();
        var parents = new Stack<NodeFrame>();
        JsonNode? result = null;
        var finished = false;
        do
        {
            if (buffer.Length - count < 12291) Array.Resize(ref buffer, checked(buffer.Length * 2));
            var read = text.Read(chars, 0, chars.Length);
            finished = read == 0;
            count += encoder.GetBytes(chars.AsSpan(0, read), buffer.AsSpan(count), finished);
            var reader = new Utf8JsonReader(buffer.AsSpan(0, count), finished, state);
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.PropertyName:
                        parents.Peek().Property = reader.GetString();
                        break;
                    case JsonTokenType.EndArray:
                    case JsonTokenType.EndObject:
                        Attach(parents.Pop().Finish());
                        break;
                    default:
                        JsonNode? node = reader.TokenType switch
                        {
                            JsonTokenType.StartObject => new JsonObject(),
                            JsonTokenType.StartArray => new JsonArray(),
                            _ => JsonNode.Parse(buffer.AsSpan((int)reader.TokenStartIndex,
                                (int)(reader.BytesConsumed - reader.TokenStartIndex)))
                        };
                        if (node is JsonObject or JsonArray) parents.Push(new NodeFrame(node));
                        else Attach(node);
                        break;
                }
            }
            var consumed = (int)reader.BytesConsumed;
            state = reader.CurrentState;
            buffer.AsSpan(consumed, count - consumed).CopyTo(buffer);
            count -= consumed;
        } while (!finished);
        return result;

        void Attach(JsonNode? node)
        {
            if (parents.TryPeek(out var parent)) parent.Add(node);
            else result = node;
        }
    }

    private sealed class NodeFrame(JsonNode node)
    {
        internal string? Property;
        private List<KeyValuePair<string, JsonNode?>>? _duplicates;
        internal void Add(JsonNode? child)
        {
            if (node is JsonArray array) { array.Add(child); return; }
            var obj = (JsonObject)node;
            if (_duplicates is null && obj.ContainsKey(Property!)) _duplicates = new();
            if (_duplicates is not null) _duplicates.Add(new(Property!, child));
            else obj.Add(Property!, child);
        }

        internal JsonNode Finish()
        {
            if (_duplicates is null) return node;
            // Preserve JsonNode's lazy duplicate-key behavior: an unknown nested
            // object can be ignored, while accessing its members still throws.
            using var bytes = new MemoryStream();
            using (var writer = new Utf8JsonWriter(new StreamBuffer(bytes)))
            {
                writer.WriteStartObject();
                foreach (var pair in ((JsonObject)node).Concat(_duplicates))
                {
                    writer.WritePropertyName(pair.Key);
                    if (pair.Value is null) writer.WriteNullValue();
                    else pair.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return JsonNode.Parse(bytes.GetBuffer().AsSpan(0, (int)bytes.Length))!;
        }
    }
}
