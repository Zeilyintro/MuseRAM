using System.Diagnostics;

namespace MuseRAM.App;

internal sealed class EngineDisconnectRecovery
{
    private bool _handled;

    internal void Handle(bool closing, bool mainVisible, Func<bool> askRestart,
        Action releaseInstance, Action<ProcessStartInfo> start, Action exit, Action<Exception> failed)
    {
        if (_handled) return;
        _handled = true;
        try
        {
            if (!closing && mainVisible && askRestart())
            {
                releaseInstance();
                start(new ProcessStartInfo(TaskbarIdentity.EnginePath) { UseShellExecute = true });
            }
        }
        catch (Exception exception) { failed(exception); }
        finally { exit(); }
    }
}
