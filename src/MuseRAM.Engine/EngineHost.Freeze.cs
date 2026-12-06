using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly ProcessFreezeController _freezes = new(new WindowsProcessSuspender());
    internal ProcessFreezeController Freezes => _freezes;

    internal void ThawAllFromUser() => ReportThaw(_freezes.ThawAll(ThawReason.User), announce: true);

    internal void ThawOnForeground(int processId)
    {
        if (_freezes.FrozenApplications.Count == 0) return;
        if (_freezes.ThawProcess(processId, ThawReason.Foreground) is { } result) ReportThaw(new[] { result });
    }

    internal void ReconcileFreezes()
    {
        if (_freezes.FrozenApplications.Count == 0) return;
        ReportThaw(_freezes.Reconcile(_families));
    }

    internal void ShutdownFreeze() => ReportThaw(_freezes.ThawAll(ThawReason.Exit));

    internal void ReportThaw(IReadOnlyList<ThawResult> results, bool announce = false)
    {
        if (results.Count == 0) return;
        foreach (var result in results)
        {
            _diagnosticLog.Info(
                $"Thawed {result.Application.DisplayName} ({result.Application.FamilyKey}), reason {result.Reason}, " +
                $"frozen {(DateTimeOffset.UtcNow - result.Application.FrozenAt).TotalMinutes:0.#} min, " +
                $"resume failures {result.ResumeFailures}.");
        }
        PersistFrozenProcesses();
        FreezeEvent?.Invoke(() => new(EngineEventKind.Thawed, Thawed: new(
            results.Select(result => new EngineThawResult(result.Application.FamilyKey,
                result.Application.DisplayName, result.Reason, result.ResumeFailures)).ToArray(),
            announce || results.Any(result => result.Reason == ThawReason.User),
            announce || results.Any(result => result.Reason is ThawReason.Foreground or ThawReason.NewProcess))));
        NotifyCoreSnapshot(EngineSnapshotReason.StateChanged);
    }

    internal void PersistFrozenProcesses(IEnumerable<FrozenProcessIdentity>? pending = null)
    {
        try
        {
            var identities = _freezes.FrozenApplications
                .SelectMany(application => application.Processes)
                .Concat(pending ?? Array.Empty<FrozenProcessIdentity>())
                .Distinct()
                .ToArray();
            _frozenProcessStore.Save(identities);
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to record frozen processes.", exception);
        }
    }

    internal void ResumeFreezesLeftByPreviousRun()
    {
        try
        {
            if (!_frozenProcessStore.Exists) return;
            var left = _frozenProcessStore.Load();
            var suspender = new WindowsProcessSuspender();
            foreach (var process in left)
            {
                // False when the process has exited or the PID now belongs to another process.
                var resumed = suspender.TryResume(process.ProcessId, process.StartTimeFileTimeUtc);
                _diagnosticLog.Info($"Frozen process left by the previous run: pid {process.ProcessId}, resumed={resumed}.");
            }
            _frozenProcessStore.Delete();
        }
        catch (Exception exception)
        {
            _diagnosticLog.Warning("Unable to resume processes left frozen by the previous run.", exception);
        }
    }
}
