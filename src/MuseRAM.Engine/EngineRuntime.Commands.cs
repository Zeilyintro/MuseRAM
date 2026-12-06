using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    public async Task<EngineRunResult> OptimizeAsync(OptimizeCommand command)
    {
        if (IsBusy) return new(EngineRunResultCode.Busy);
        var hooks = new RuntimeRunHooks(this, command);
        return await RunCommandAsync(hooks, () => _engine.RunOptimizationAsync(
            manual: true, scheduled: false, snapshotAlreadyRefreshed: false,
            hasExplicitTarget: command.Target is not null, longIdle: false,
            protectedTarget: command.Target?.ProtectedExecutablePaths is { } paths
                ? new(command.Target.FamilyKey, command.Target.DisplayName, paths) : null,
            applicationRule: null, hooks: hooks));
    }

    public async Task<EngineRunResult> GlobalReclaimAsync()
    {
        if (IsBusy) return new(EngineRunResultCode.Busy);
        var hooks = new RuntimeRunHooks(this);
        return await RunCommandAsync(hooks, () => _engine.RunGlobalReclaimAsync(false, hooks));
    }

    private async Task<EngineRunResult> RunCommandAsync(RuntimeRunHooks hooks, Func<Task> run)
    {
        if (_shutdownRequested) return new(EngineRunResultCode.Failed);
        var task = ExecuteAsync();
        _activeCommand = task;
        return await task;

        async Task<EngineRunResult> ExecuteAsync()
        {
            try { await run(); }
            catch (Exception exception)
            {
                _engine.DiagnosticLog.Warning("Engine command failed.", exception);
                hooks.SetRunResult(EngineRunResultCode.Failed);
            }
            return hooks.Result;
        }
    }

    private Task _activeCommand = Task.CompletedTask;
}
