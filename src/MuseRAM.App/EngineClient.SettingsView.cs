namespace MuseRAM.App;

internal sealed class SettingsView
{
    internal long Revision { get; private set; } = -1;
    internal LocalSettings Settings { get; private set; } = new();
    internal void Accept(long revision, LocalSettings settings)
    {
        if (revision <= Revision) return;
        Revision = revision;
        Settings = settings.DeepClone();
    }
}
