using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseRAM.Engine.ConfigSync;

public sealed record SyncItem
{
    public required string Key { get; init; }
    public required SyncCategory Category { get; init; }
    public JsonElement? Value { get; init; }
    public required DateTimeOffset ModifiedUtc { get; init; }
    public required string DeviceId { get; init; }
    public bool Deleted { get; init; }
}

public sealed record SyncDocument
{
    public const string CurrentFormat = "museram-config";
    public const int CurrentSchemaVersion = 1;
    public string Format { get; init; } = CurrentFormat;
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string AppVersion { get; init; } = typeof(LocalSettings).Assembly.GetName().Version?.ToString() ?? string.Empty;
    public DateTimeOffset ExportedAtUtc { get; init; }
    public string DeviceId { get; init; } = string.Empty;
    public string DeviceName { get; init; } = string.Empty;
    public IReadOnlyList<SyncItem> Items { get; init; } = Array.Empty<SyncItem>();
}

public enum ConfigFileReadStatus { Success, InvalidFormat, UnsupportedVersion, Corrupt }
public sealed record ConfigFileReadResult(ConfigFileReadStatus Status, SyncDocument? Document = null, string? Error = null);
public enum SyncMergeMode { Automatic, ImportFile }
public enum SyncChangeKind { Added, Modified, Deleted }
public sealed record SyncChange(string Key, SyncCategory Category, SyncChangeKind Kind);
public sealed record SyncSkippedItem(string Key, string Reason);

public sealed class SyncMergePlan
{
    public SyncMergeMode Mode { get; internal init; }
    public ConfigFileReadStatus Status { get; internal init; } = ConfigFileReadStatus.Success;
    public string? Error { get; internal init; }
    public IReadOnlyList<SyncItem> Items { get; internal init; } = Array.Empty<SyncItem>();
    public IReadOnlyList<SyncChange> Changes { get; internal set; } = Array.Empty<SyncChange>();
    /// <summary>Populated by Apply; cleared on each application of this plan.</summary>
    public IReadOnlyList<SyncSkippedItem> SkippedItems { get; internal set; } = Array.Empty<SyncSkippedItem>();
    public IReadOnlyList<SyncSkippedItem> ConflictItems { get; internal set; } = Array.Empty<SyncSkippedItem>();
}

public sealed record SyncStateEntry(string ContentHash, DateTimeOffset ModifiedUtc, string DeviceId, bool Deleted);
public sealed class SyncState
{
    public string DeviceId { get; init; } = Guid.NewGuid().ToString("D");
    public Dictionary<string, SyncStateEntry> Items { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Call after persisting Apply's result. Hash the actual normalized settings, retain local
    /// entries absent from an import, and acknowledge only successfully applied remote entries.
    /// The returned state is owned and saved by the caller; no IO occurs here.
    /// </summary>
    public SyncState Acknowledge(LocalSettings applied, SyncMergePlan plan, DateTimeOffset now, KnownFolderMap folders)
    {
        if (plan.Status != ConfigFileReadStatus.Success)
            return new SyncState { DeviceId = DeviceId, Items = new Dictionary<string, SyncStateEntry>(Items, StringComparer.Ordinal) };
        var captured = SyncItems.Capture(applied, this, now, folders).State;
        var skipped = plan.SkippedItems.Concat(plan.ConflictItems).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var item in plan.Items)
        {
            if (skipped.Contains(item.Key)) continue;
            if (captured.Items.TryGetValue(item.Key, out var actual) && actual.Deleted == item.Deleted)
                captured.Items[item.Key] = actual with { ModifiedUtc = item.ModifiedUtc, DeviceId = item.DeviceId };
            else if (item.Deleted && SyncCatalog.Find(item.Key) is not null)
                captured.Items[item.Key] = new SyncStateEntry(SyncJson.Hash(null, true), item.ModifiedUtc, item.DeviceId, true);
        }
        return captured;
    }

    /// <summary>
    /// Low-level seeding from validated items. For Apply results use Acknowledge, which also
    /// handles normalization, skipped values and target entries absent from an import.
    /// </summary>
    public SyncState WithItems(IReadOnlyList<SyncItem> items) => new()
    {
        DeviceId = DeviceId,
        Items = items.Where(item => SyncCatalog.Find(item.Key) is not null)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group =>
            {
                var item = group.Last();
                return new SyncStateEntry(SyncJson.Hash(item.Value, item.Deleted), item.ModifiedUtc, item.DeviceId, item.Deleted);
            }, StringComparer.Ordinal)
    };
}

public sealed record SyncSnapshot(IReadOnlyList<SyncItem> Items, SyncState State);

internal static class SyncJson
{
    // Deliberately not cached in a static field.
    internal static JsonSerializerOptions Options() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true
    };

    internal static string Hash(JsonElement? value, bool deleted) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            deleted ? "deleted" : Canonical(value))));

    internal static string Canonical(JsonElement? value)
    {
        using var buffer = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer)) WriteCanonical(writer, value);
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement? value)
    {
        if (value is null || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            writer.WriteNullValue();
            return;
        }
        var element = value.Value;
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(writer, property.Value);
            }
            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var child in element.EnumerateArray()) WriteCanonical(writer, child);
            writer.WriteEndArray();
        }
        else element.WriteTo(writer);
    }
}
