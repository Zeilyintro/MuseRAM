using System.IO;

namespace MuseRAM.App;

/// <summary>
/// Display names for the health page. Families are keyed by install location, so two programs
/// can share an executable name (Claude desktop and Claude Code are both claude.exe). Names stay
/// as they are unless they collide; then the program's own product name is used when it tells
/// them apart, otherwise the name gets a short suffix from the folder that differs (the same rule
/// as the benefit learning list). One map per page keeps a program's name the same everywhere.
/// </summary>
public static class HealthNames
{
    public static IReadOnlyDictionary<string, string> Resolve(
        IEnumerable<(string Key, string Name)> entries,
        Func<string, string?> productName,
        string suffixFormat)
    {
        var unique = entries
            .Where(entry => !string.IsNullOrEmpty(entry.Key))
            .GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in unique.GroupBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var members = group.ToArray();
            if (members.Length == 1)
            {
                names[members[0].Key] = members[0].Name;
                continue;
            }
            var products = members.Select(member => productName(member.Key)?.Trim()).ToArray();
            var productsTell = products.All(product => !string.IsNullOrEmpty(product)) &&
                               products.Distinct(StringComparer.CurrentCultureIgnoreCase).Count() == members.Length;
            for (var index = 0; index < members.Length; index++)
            {
                if (productsTell)
                {
                    names[members[index].Key] = products[index]!;
                    continue;
                }
                var others = members.Where((_, other) => other != index).Select(member => PseudoPath(member.Key));
                var folder = BenefitLearningListView.DistinguishingFolder(PseudoPath(members[index].Key), others);
                names[members[index].Key] = folder.Length == 0
                    ? members[index].Name
                    : string.Format(suffixFormat, members[index].Name, folder);
            }
        }
        return names;
    }

    /// <summary>
    /// A path-like string for a family key so folder differences can be found:
    /// <c>directory:</c> keys hold the install folder, <c>package:</c> keys a package name,
    /// <c>path:</c> keys an executable path.
    /// </summary>
    internal static string PseudoPath(string key)
    {
        var separator = key.IndexOf(':');
        if (separator <= 0) return key;
        var kind = key[..separator];
        var value = key[(separator + 1)..];
        return kind switch
        {
            "directory" => Path.Combine(value, "app.exe"),
            "package" => Path.Combine("packages", value, "app.exe"),
            _ => value
        };
    }
}
