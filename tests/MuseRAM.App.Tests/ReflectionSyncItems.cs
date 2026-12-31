using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

internal static class ReflectionSyncItems
{
    public static SyncSnapshot Capture(LocalSettings settings, SyncState state, DateTimeOffset now, KnownFolderMap folders)
    {
        var items = new List<SyncItem>();
        var entries = new Dictionary<string, SyncStateEntry>(StringComparer.Ordinal);
        foreach (var field in SyncCatalog.Fields.Where(field => field.IsSynced))
        {
            var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
            var value = property.GetValue(settings);
            // With explicit rules, this field is a legacy mirror derived by the saving layer.
            if (field.PropertyName == nameof(LocalSettings.ProtectRelatedProcesses) && settings.ApplicationProtectionRules is not null)
            {
                var rules = ApplicationProtectionSettings.Resolve(settings);
                value = rules.Count == 0 || rules.Any(rule => rule.ProtectEntireFamily);
            }
            if (field.ItemPrefix is null)
                CaptureValue("setting:" + field.PropertyName, field.Category!.Value,
                    JsonSerializer.SerializeToElement(value, StorageJsonContext.Default.GetTypeInfo(property.PropertyType)!));
            else
            {
                // Resolve the old ProtectedPaths mirror without changing the source settings.
                var values = field.PropertyName == nameof(LocalSettings.ApplicationProtectionRules)
                    ? ApplicationProtectionSettings.Resolve(settings) : value as IEnumerable;
                if (values is null) continue;
                foreach (var child in values)
                {
                    if (child is null) continue;
                    var portable = ReflectionSyncItemCodec.Transform(child, folders, portable: true);
                    CaptureValue(field.ItemPrefix + ReflectionSyncItemCodec.Identity(portable), field.Category!.Value, portable);
                }
            }
        }

        foreach (var (key, previous) in state.Items)
        {
            var field = SyncCatalog.Find(key);
            if (entries.ContainsKey(key) || field is null) continue;
            var timestamp = previous.Deleted ? previous.ModifiedUtc : now;
            if (previous.Deleted && now - timestamp > TimeSpan.FromDays(90)) continue;
            var author = previous.Deleted ? previous.DeviceId : state.DeviceId;
            items.Add(new SyncItem { Key = key, Category = field.Category!.Value, Deleted = true,
                ModifiedUtc = timestamp, DeviceId = author });
            entries[key] = new SyncStateEntry(SyncJson.Hash(null, true), timestamp, author, true);
        }
        return new SyncSnapshot(items.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray(),
            new SyncState { DeviceId = state.DeviceId, Items = entries });

        void CaptureValue(string key, SyncCategory category, JsonElement value)
        {
            var hash = SyncJson.Hash(value, false);
            var unchanged = state.Items.TryGetValue(key, out var previous) && !previous.Deleted && previous.ContentHash == hash;
            var timestamp = unchanged ? previous!.ModifiedUtc : now;
            var author = unchanged ? previous!.DeviceId : state.DeviceId;
            items.Add(new SyncItem { Key = key, Category = category, Value = value, ModifiedUtc = timestamp, DeviceId = author });
            entries[key] = new SyncStateEntry(hash, timestamp, author, false);
        }
    }
}

internal static class ReflectionSyncItemCodec
{
    internal static JsonElement Transform(object value, KnownFolderMap folders, bool portable)
    {
        var node = JsonSerializer.SerializeToNode(value, StorageJsonContext.Default.GetTypeInfo(value.GetType())!)!.AsObject();
        switch (value)
        {
            case ApplicationProtectionRule:
                Path(node, "ApplicationExecutablePath");
                Paths(node, "ProtectedExecutablePaths");
                break;
            case ApplicationOptimizationRule:
                if (node["Targets"] is JsonArray targets)
                    foreach (var target in targets.OfType<JsonObject>())
                    {
                        Path(target, "Path");
                        Paths(target, "ExecutablePaths");
                    }
                break;
            case ApplicationStableAnchorSetting:
                foreach (var name in new[] { "FamilyKey", "ScopeKey" })
                    if (node[name] is JsonValue text && text.TryGetValue<string>(out var identity))
                        node[name] = folders.TransformIdentity(identity, portable);
                break;
        }
        return JsonSerializer.SerializeToElement(node, StorageJsonContext.Default.JsonObject);

        string ConvertPath(string path) => portable ? folders.ToPortable(path) : folders.Expand(path);
        void Path(JsonObject parent, string name)
        {
            if (parent[name] is JsonValue text && text.TryGetValue<string>(out var path)) parent[name] = ConvertPath(path);
        }
        void Paths(JsonObject parent, string name)
        {
            if (parent[name] is JsonArray paths)
                for (var index = 0; index < paths.Count; index++)
                    if (paths[index] is JsonValue text && text.TryGetValue<string>(out var path)) paths[index] = ConvertPath(path);
        }
    }

    internal static string Identity(JsonElement value)
    {
        foreach (var name in new[] { "Id", "ApplicationExecutablePath", "ScopeKey" })
            if (value.TryGetProperty(name, out var id) && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                return id.GetString()!.Trim().ToLowerInvariant();
        throw new JsonException("Entry has no stable identity.");
    }

    internal static object Parse(SyncField field, SyncItem item, KnownFolderMap folders)
    {
        var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
        var type = field.ItemPrefix is null ? property.PropertyType : property.PropertyType.GetGenericArguments()[0];
        if (item.Value is null) throw new JsonException("Entry has no value.");
        var value = item.Value.Value.Deserialize(StorageJsonContext.Default.GetTypeInfo(type)!);
        if (value is null)
        {
            if (field.PropertyName is nameof(LocalSettings.ActiveCustomProfileId) or nameof(LocalSettings.ActiveCustomStableStateSuppressionProfileId))
                return null!;
            throw new JsonException("Null is not valid for this setting.");
        }
        if (value is SystemCleanItems flags ? (flags & ~SystemCleanPolicy.All) != 0 : type.IsEnum && !Enum.IsDefined(type, value)) throw new JsonException("Unknown enum value.");
        if (field.ItemPrefix is null) return value;
        if (field.ItemPrefix + Identity(item.Value.Value) != item.Key) throw new JsonException("Entry identity does not match its key.");
        value = Transform(value, folders, portable: false).Deserialize(StorageJsonContext.Default.GetTypeInfo(type)!)!;
        // Validate in isolation using existing policies, so a bad child cannot poison the final Normalize.
        switch (value)
        {
            case CustomOptimizationProfile profile:
                if (string.IsNullOrWhiteSpace(profile.Name)) throw new JsonException("Profile name is required.");
                value = CustomProfilePolicy.Normalize(profile);
                break;
            case CustomStableStateSuppressionProfile profile:
                if (string.IsNullOrWhiteSpace(profile.Name)) throw new JsonException("Profile name is required.");
                value = CustomStableStateSuppressionProfilePolicy.Normalize(profile);
                break;
            case ApplicationProtectionRule rule:
                RequirePath(rule.ApplicationExecutablePath);
                if (rule.ProtectedExecutablePaths is null) throw new JsonException("Protected paths are required.");
                foreach (var path in rule.ProtectedExecutablePaths) RequirePath(path);
                if (!rule.ProtectEntireFamily && rule.ProtectedExecutablePaths.Count == 0) throw new JsonException("Protection rule has no targets.");
                break;
            case ApplicationOptimizationRule rule:
                if (rule.Targets is null || rule.Targets.Count == 0) throw new JsonException("Optimization rule has no targets.");
                foreach (var target in rule.Targets)
                {
                    if (target is null || !Enum.IsDefined(target.TargetType) || target.ExecutablePaths is null)
                        throw new JsonException("Invalid optimization target.");
                    RequirePath(target.Path);
                    foreach (var path in target.ExecutablePaths) RequirePath(path);
                }
                break;
            case ApplicationStableAnchorSetting anchor:
                if (string.IsNullOrWhiteSpace(anchor.FamilyKey) || string.IsNullOrWhiteSpace(anchor.ScopeKey) ||
                    !Enum.IsDefined(anchor.Mode) || anchor.FixedAnchorBytes < 0) throw new JsonException("Invalid stable anchor.");
                break;
        }
        return value;
    }

    private static void RequirePath(string path)
    {
        // An unknown folder token must not turn into a relative path beneath the program directory.
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith('%') || !System.IO.Path.IsPathFullyQualified(path) ||
            !ExecutablePathIdentity.TryNormalize(path, out _)) throw new JsonException("Invalid or unresolved executable path.");
    }
}
