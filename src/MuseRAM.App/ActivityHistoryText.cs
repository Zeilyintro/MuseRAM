namespace MuseRAM.App;

public static class ActivityHistoryText
{
    public static string Format(this ActivityHistoryEntry entry, UiLanguage language)
    {
        if (!string.IsNullOrWhiteSpace(entry.LegacyText)) return entry.LegacyText;
        if (string.IsNullOrWhiteSpace(entry.ResourceKey)) return string.Empty;

        var texts = UiTextCatalog.For(language);
        var arguments = entry.Arguments?.Cast<object?>().ToArray() ?? Array.Empty<object?>();
        if (!string.IsNullOrWhiteSpace(entry.NestedResourceKey))
        {
            var nestedFormat = texts.GetValueOrDefault(entry.NestedResourceKey, entry.NestedResourceKey);
            var nested = string.Format(nestedFormat, (entry.NestedArguments ?? Array.Empty<string>()).Cast<object?>().ToArray());
            if (entry.NestedArgumentIndex >= 0 && entry.NestedArgumentIndex < arguments.Length)
                arguments[entry.NestedArgumentIndex] = nested;
        }

        var format = texts.GetValueOrDefault(entry.ResourceKey, entry.ResourceKey);
        return $"{entry.OccurredAt.ToLocalTime():HH:mm:ss}  {string.Format(format, arguments)}";
    }
}
