using System.Windows;

namespace MuseRAM.App;

// Populate without an owner: per-key changes cannot invalidate any window. Publishing the
// completed dictionary is a single merged-collection Add/Replace notification to WPF.
internal sealed class UiLanguageResources
{
    private ResourceDictionary? _dictionary;
    private UiLanguage? _language;
    internal int PublicationCount { get; private set; }
    internal Action<bool>? EntryWritten { get; init; }

    internal void Apply(ResourceDictionary owner, UiLanguage language)
    {
        if (_language == language) return;
        var next = new ResourceDictionary();
        foreach (var pair in UiTextCatalog.For(language))
        {
            next[pair.Key] = pair.Value;
            EntryWritten?.Invoke(owner.MergedDictionaries.Contains(next));
        }
        if (_dictionary is null) owner.MergedDictionaries.Add(next);
        else owner.MergedDictionaries[owner.MergedDictionaries.IndexOf(_dictionary)] = next;
        _dictionary = next;
        _language = language;
        PublicationCount++;
    }
}
