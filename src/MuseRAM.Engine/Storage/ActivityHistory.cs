using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public sealed record ActivityHistoryEntry(
    DateTimeOffset OccurredAt,
    string? ResourceKey,
    IReadOnlyList<string> Arguments,
    string? NestedResourceKey = null,
    IReadOnlyList<string>? NestedArguments = null,
    int NestedArgumentIndex = 0,
    string? LegacyText = null)
{
    public static ActivityHistoryEntry Create(
        string resourceKey,
        IEnumerable<object?>? arguments = null,
        string? nestedResourceKey = null,
        IEnumerable<object?>? nestedArguments = null,
        int nestedArgumentIndex = 0,
        DateTimeOffset? occurredAt = null) =>
        new(
            occurredAt ?? DateTimeOffset.Now,
            resourceKey,
            ToText(arguments),
            nestedResourceKey,
            ToText(nestedArguments),
            nestedArgumentIndex);

    public static ActivityHistoryEntry FromLegacy(string text) =>
        new(DateTimeOffset.MinValue, null, Array.Empty<string>(), LegacyText: text);

    private static IReadOnlyList<string> ToText(IEnumerable<object?>? values) =>
        values?.Select(value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty).ToArray() ??
        Array.Empty<string>();
}

public sealed record ActivityHistoryDocument(int SchemaVersion, IReadOnlyList<ActivityHistoryEntry> Records);

public sealed class ActivityHistoryStore
{
    private const int MaximumEntries = 30;
    private const int CurrentSchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;

    public ActivityHistoryStore(string? path = null)
    {
        _path = path ?? AppDataPaths.HistoryFile;
    }

    public IReadOnlyList<ActivityHistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(_path)) return Array.Empty<ActivityHistoryEntry>();
            var node = JsonNode.Parse(File.ReadAllText(_path));
            var records = node switch
            {
                JsonArray legacy => legacy
                    .Select(item => item?.GetValue<string>())
                    .Where(entry => !string.IsNullOrWhiteSpace(entry))
                    .Select(entry => ActivityHistoryEntry.FromLegacy(entry!)),
                JsonObject document when document["SchemaVersion"]?.GetValue<int>() <= CurrentSchemaVersion &&
                                         document["Records"] is JsonArray entries =>
                    entries.Deserialize<List<ActivityHistoryEntry>>(JsonOptions) ?? new List<ActivityHistoryEntry>(),
                _ => Array.Empty<ActivityHistoryEntry>()
            };
            return records
                .Where(entry => !string.IsNullOrWhiteSpace(entry.LegacyText) ||
                                !string.IsNullOrWhiteSpace(entry.ResourceKey))
                .Take(MaximumEntries)
                .ToArray();
        }
        catch
        {
            return Array.Empty<ActivityHistoryEntry>();
        }
    }

    public void Save(IEnumerable<ActivityHistoryEntry> entries)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = _path + ".tmp";
        var values = entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.LegacyText) ||
                            !string.IsNullOrWhiteSpace(entry.ResourceKey))
            .Take(MaximumEntries)
            .ToArray();
        File.WriteAllText(
            temporaryPath,
            JsonSerializer.Serialize(new ActivityHistoryDocument(CurrentSchemaVersion, values), JsonOptions));
        File.Move(temporaryPath, _path, true);
    }
}
