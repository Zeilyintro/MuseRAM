using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuseRAM.Engine.Protocol;

// RFC 7386: object members merge recursively; arrays are atomic; null removes a member.
public static class SettingsMergePatch
{
    public static JsonObject Create(LocalSettings before, LocalSettings after) =>
        Difference(Document(before), Document(after));

    public static LocalSettings Apply(LocalSettings current, JsonObject patch)
    {
        var target = Document(current);
        Merge(target, patch);
        return target.Deserialize(EngineJsonContext.Default.LocalSettings)!;
    }

    private static JsonObject Document(LocalSettings settings) =>
        JsonSerializer.SerializeToNode(settings, EngineJsonContext.Default.LocalSettings)!.AsObject();

    private static JsonObject Difference(JsonObject before, JsonObject after)
    {
        var patch = new JsonObject();
        foreach (var pair in after)
        {
            before.TryGetPropertyValue(pair.Key, out var old);
            if (JsonNode.DeepEquals(old, pair.Value)) continue;
            patch[pair.Key] = old is JsonObject oldObject && pair.Value is JsonObject newObject
                ? Difference(oldObject, newObject) : pair.Value?.DeepClone();
        }
        foreach (var pair in before)
            if (!after.ContainsKey(pair.Key)) patch[pair.Key] = null;
        return patch;
    }

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var pair in patch)
        {
            if (pair.Value is null) target.Remove(pair.Key);
            else if (pair.Value is JsonObject members)
            {
                var child = target[pair.Key] as JsonObject ?? new JsonObject();
                if (target[pair.Key] is not JsonObject) target[pair.Key] = child;
                Merge(child, members);
            }
            else target[pair.Key] = pair.Value.DeepClone();
        }
    }
}
