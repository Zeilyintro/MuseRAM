using System.IO;
using System.Text.Json;

namespace MuseRAM.Engine.ConfigSync;

public static class ConfigFile
{
    /// <summary>ExportedAtUtc is the explicit write clock, also used for tombstone retention.</summary>
    public static void Write(Stream stream, SyncDocument document)
    {
        if (document.Format != SyncDocument.CurrentFormat || document.SchemaVersion != SyncDocument.CurrentSchemaVersion)
            throw new ArgumentException("Cannot write an unsupported configuration document.", nameof(document));
        var retained = document.Items.Where(item => SyncCatalog.Find(item.Key) is not null &&
            (!item.Deleted || document.ExportedAtUtc - item.ModifiedUtc <= TimeSpan.FromDays(90)))
            .Select(item => item with { Category = SyncCatalog.Find(item.Key)!.Category!.Value, Value = item.Deleted ? null : item.Value })
            .OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        StreamingJson.Write(stream, document with { Items = retained }, SyncJsonContext.Default.SyncDocument);
    }

    public static ConfigFileReadResult Read(Stream stream)
    {
        try
        {
            using var json = JsonDocument.Parse(stream);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Corrupt("Configuration must be an object.");
            if (!root.TryGetProperty("format", out var format) || format.ValueKind != JsonValueKind.String || format.GetString() != SyncDocument.CurrentFormat)
                return new(ConfigFileReadStatus.InvalidFormat, Error: "Expected museram-config.");
            if (!root.TryGetProperty("schemaVersion", out var version) || !version.TryGetInt32(out var schema) || schema < 1)
                return Corrupt("Missing or invalid schemaVersion.");
            if (schema > SyncDocument.CurrentSchemaVersion)
                return new(ConfigFileReadStatus.UnsupportedVersion, Error: "The configuration schema is newer than this application supports.");
            if (!root.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array)
                return Corrupt("Missing items array.");
            var items = new List<SyncItem>();
            foreach (var element in array.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String)
                    return Corrupt("Entry has no key.");
                var field = SyncCatalog.Find(key.GetString()!);
                // Inspect the key before decoding: even future category names/values must be ignored.
                if (field is null) continue;
                if (!element.TryGetProperty("modifiedUtc", out var modified) || !modified.TryGetDateTimeOffset(out var timestamp) ||
                    !element.TryGetProperty("deviceId", out var device) || device.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(device.GetString()) ||
                    !element.TryGetProperty("deleted", out var deleted) || deleted.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Corrupt("Invalid entry metadata.");
                JsonElement? value = element.TryGetProperty("value", out var content) ? content.Clone() : null;
                items.Add(new SyncItem { Key = key.GetString()!, Category = field.Category!.Value,
                    ModifiedUtc = timestamp, DeviceId = device.GetString()!, Deleted = deleted.GetBoolean(),
                    Value = deleted.GetBoolean() ? null : value });
            }
            var exported = root.TryGetProperty("exportedAtUtc", out var date) && date.TryGetDateTimeOffset(out var parsedDate)
                ? parsedDate : default;
            return new(ConfigFileReadStatus.Success, new SyncDocument
            {
                ExportedAtUtc = exported, DeviceId = Text("deviceId"), DeviceName = Text("deviceName"),
                AppVersion = Text("appVersion"), Items = items
            });
            string Text(string name) => root.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()! : string.Empty;
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException or ArgumentException or NotSupportedException or ObjectDisposedException)
        {
            return Corrupt(exception.Message);
        }
    }

    public static string SuggestedFileName(DateTimeOffset now) => $"MuseRAM-配置-{now:yyyy-MM-dd}.json";
    private static ConfigFileReadResult Corrupt(string error) => new(ConfigFileReadStatus.Corrupt, Error: error);
}
