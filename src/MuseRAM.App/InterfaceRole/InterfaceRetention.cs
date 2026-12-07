namespace MuseRAM.App;

internal sealed class InterfaceRetention
{
    internal static readonly TimeSpan TrimDelay = TimeSpan.FromSeconds(5);
    private bool _hidden;

    internal void Update(bool visible, bool changing, bool keep, Action<TimeSpan> schedule, Action cancel)
    {
        if (visible)
        {
            _hidden = false;
            cancel();
        }
        else if (keep && !changing && !_hidden)
        {
            _hidden = true;
            schedule(TrimDelay);
        }
    }
}
