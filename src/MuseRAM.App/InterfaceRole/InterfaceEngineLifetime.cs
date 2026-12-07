namespace MuseRAM.App;

// The interface owns only its client. Closing it must leave monitoring, caps and freezes alive.
internal sealed class InterfaceEngineLifetime(EngineClient client) : IEngineLifetime
{
    internal static void Close(CloseButtonBehavior behavior, Action closeInterface, Action exitEngine)
    {
        if (behavior == CloseButtonBehavior.MinimizeToTray) closeInterface();
        else exitEngine();
    }

    public void Prepare(EngineStartupStage stage, Action? afterCaps = null, Action? afterFreezes = null) { }
    public Task StartAsync() => Task.CompletedTask;
    public async Task CloseAsync(Func<Task> drainClient, Action removeForegroundHook, Action stopInterface)
    {
        await drainClient();
        client.Dispose();
        stopInterface();
    }
}
