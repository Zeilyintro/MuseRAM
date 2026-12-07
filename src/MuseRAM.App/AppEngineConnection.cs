using System.Windows.Threading;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

internal interface IEngineLifetime
{
    void Prepare(EngineStartupStage stage, Action? afterCaps = null, Action? afterFreezes = null);
    Task StartAsync();
    Task CloseAsync(Func<Task> drainClient, Action removeForegroundHook, Action stopInterface);
}

// Only this composition root knows both the hosted role and its UI client.
internal sealed class AppEngineConnection(EngineHostRole role) : IEngineLifetime
{
    internal static async Task<(EngineClient Client, IEngineLifetime Lifetime)> CreateAsync(Dispatcher dispatcher)
    {
        var context = new DispatcherSynchronizationContext(dispatcher, DispatcherPriority.Background);
        var role = new EngineHostRole(typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown", context,
            () => new UiYield(continuation => Dispatcher.Yield(DispatcherPriority.Render).GetAwaiter().OnCompleted(continuation)),
            typeof(App).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        var client = new EngineClient(await role.OpenConnectionAsync(() => new LoopbackEngineChannel(context)), context);
        await client.ConnectAsync(buildId: typeof(App).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        return (client, new AppEngineConnection(role));
    }

    public void Prepare(EngineStartupStage stage, Action? afterCaps = null, Action? afterFreezes = null) =>
        role.PrepareStage(stage, afterCaps, afterFreezes);

    public Task StartAsync() => role.StartAsync();
    public async Task CloseAsync(Func<Task> drainClient, Action removeForegroundHook, Action stopInterface)
    {
        await role.CloseAsync(drainClient, removeForegroundHook, stopInterface);
        role.Dispose();
    }
}
