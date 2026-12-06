namespace MuseRAM.Engine.ConfigSync;

/// <summary>Injected Windows folders. No environment access or filesystem access is performed.</summary>
public sealed class KnownFolderMap
{
    private readonly KeyValuePair<string, string>[] _folders;

    public KnownFolderMap(IReadOnlyDictionary<string, string> folders)
    {
        var allowed = new[] { "%USERPROFILE%", "%LOCALAPPDATA%", "%APPDATA%", "%PROGRAMFILES%", "%PROGRAMFILES(X86)%", "%WINDIR%" };
        _folders = folders.Select(pair => new KeyValuePair<string, string>(pair.Key.ToUpperInvariant(), Clean(pair.Value)))
            .Where(pair => allowed.Contains(pair.Key, StringComparer.Ordinal) && pair.Value.Length > 0)
            .OrderByDescending(pair => pair.Value.Length).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
    }

    public string ToPortable(string path)
    {
        var comparable = Clean(path);
        foreach (var pair in _folders)
            if (HasPrefix(comparable, pair.Value)) return pair.Key + comparable[pair.Value.Length..];
        return path;
    }

    public string Expand(string path)
    {
        foreach (var pair in _folders)
            if (HasPrefix(path, pair.Key)) return pair.Value + path[pair.Key.Length..].Replace('/', '\\');
        return path;
    }

    private static string Clean(string path) => path.Replace('/', '\\').TrimEnd('\\');
    private static bool HasPrefix(string path, string prefix) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == prefix.Length || path[prefix.Length] is '\\' or '/');

    // Stable scope keys embed family/component identities, which can themselves contain paths.
    internal string TransformIdentity(string identity, bool portable)
    {
        // A scope joins complete component identities with ';'. Parse that boundary first,
        // so a later component's directory:/path: prefix is interpreted as well.
        if (identity.Contains(';'))
            return string.Join(';', identity.Split(';').Select(component => TransformIdentity(component, portable)));
        return string.Join('|', identity.Split('|').Select(segment =>
        {
            var prefix = new[] { "scope:", "component:", "directory:", "path:", "versioned:" }
                .FirstOrDefault(prefix => segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            if (prefix is not null) return prefix + TransformIdentity(segment[prefix.Length..], portable);
            return portable ? ToPortable(segment) : Expand(segment);
        }));
    }
}
