namespace MuseRAM.App;

internal static class EngineRuleText
{
    internal static string? FormatSkip(string? code, IReadOnlyList<string>? arguments, string? legacy, UiLanguage language)
    {
        if (string.IsNullOrWhiteSpace(code)) return legacy;
        var format = UiTextCatalog.For(language).GetValueOrDefault(code, code);
        return arguments is { Count: > 0 } ? string.Format(format, arguments.Cast<object?>().ToArray()) : format;
    }
}
