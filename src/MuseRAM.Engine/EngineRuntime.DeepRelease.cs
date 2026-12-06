using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    private readonly WindowsServiceManager _serviceManager = new();
    internal Func<IReadOnlyList<WindowsServiceDescriptor>>? CaptureServicesOverride;
    internal Func<string, ServiceStopResult>? StopServiceOverride;
    internal IDeepReleaseProcesses DeepReleaseProcesses { get; set; } = new DeepReleaseProcesses();
    internal Func<TimeSpan, Task> DeepReleaseDelay { get; set; } = Task.Delay;
    internal TimeSpan DeepReleaseLeaseDuration { get; set; } = TimeSpan.FromMinutes(30);

    private sealed class DeepReleaseSession(bool enhancedSafety)
    {
        public bool EnhancedSafety { get; } = enhancedSafety;
        public IReadOnlyList<DeepReleaseCandidate> Candidates = [];
        public IReadOnlyList<ServiceSuggestion> Services = [];
        public DeepReleaseTarget[] Remaining = [];
        public string[] SelectedServices = [];
        public int CandidateCount;
        public bool Started;
        public bool Completed;
        public bool Executing;
    }

    public async Task<DeepReleaseResult> PrepareDeepReleaseAsync()
    {
        var acquired = AcquireBusyLease("DeepRelease", DeepReleaseLeaseDuration);
        if (acquired.Code != BusyLeaseCode.Acquired) return new(DeepReleaseCode.Busy);
        var lease = _busyLease!;
        var session = new DeepReleaseSession(_engine.Settings.EnhancedSafety);
        lease.DeepRelease = session;
        var operation = PrepareAsync();
        lease.Operation = operation;
        var result = await operation;
        if (result.Code != DeepReleaseCode.Prepared) await ReleaseBusyLeaseAsync(lease.Id);
        return result;

        async Task<DeepReleaseResult> PrepareAsync()
        {
            try
            {
                if (!await RefreshSnapshotAsync(waitForCurrentRefresh: true)) return new(DeepReleaseCode.SnapshotUnavailable);
                if (lease.Ending) return new(DeepReleaseCode.LeaseExpired);
                var candidates = _engine.CreateDeepReleaseCandidates();
                var running = await Task.Run(CaptureServicesOverride ?? _serviceManager.CaptureRunningServices);
                if (lease.Ending) return new(DeepReleaseCode.LeaseExpired);
                var services = RelatedServiceAdvisor.Find(candidates.Select(item => item.Family).ToArray(), running);
                session.Candidates = DeepReleaseCandidateDeduplicator.RemoveServiceDuplicates(candidates, services);
                session.Services = services;
                if (session.Candidates.Count == 0 && services.Count == 0) return new(DeepReleaseCode.NoCandidates);
                return new(DeepReleaseCode.Prepared, lease.Id, session.Candidates.Select(item =>
                    new DeepReleaseCandidateDto(new(item.Family.Key, item.Family.DisplayName,
                        item.Family.Processes.FirstOrDefault()?.ExecutablePath), item.Family.WorkingSetBytes,
                        item.Activity.State, item.IsSuggested)).ToArray(), services.ToArray(), session.EnhancedSafety);
            }
            catch (Exception exception)
            {
                _engine.DiagnosticLog.Warning("Deep release preparation failed.", exception);
                return new(DeepReleaseCode.Failed);
            }
        }
    }

    public async Task<DeepReleaseResult> ExecuteDeepReleaseAsync(ExecuteDeepReleaseCommand command)
    {
        var lease = FindLease(command.LeaseId);
        if (lease?.DeepRelease is not { Started: false, Executing: false } session || !lease.Operation.IsCompleted)
            return new(DeepReleaseCode.LeaseExpired);
        session.Executing = true;
        var operation = ExecuteAsync();
        lease.Operation = operation;
        var result = await operation;
        if (result.Code != DeepReleaseCode.NeedsForceTermination) await ReleaseBusyLeaseAsync(lease.Id);
        return result;

        async Task<DeepReleaseResult> ExecuteAsync()
        {
            try
            {
                if (!await RefreshSnapshotAsync(waitForCurrentRefresh: true)) return new(DeepReleaseCode.SnapshotUnavailable);
                if (lease.Ending) return new(DeepReleaseCode.LeaseExpired);
                // Only prepared identities and services can be selected; client data never becomes an execution snapshot.
                var selected = session.Candidates.Where(candidate => command.Applications.Any(identity =>
                    string.Equals(identity.FamilyKey, candidate.Family.Key, StringComparison.OrdinalIgnoreCase))).ToArray();
                var services = session.Services.Where(item => command.ServiceNames.Contains(item.Service.Name, StringComparer.OrdinalIgnoreCase)).ToArray();
                var safeCandidates = DeepReleaseExecutionSafetyPolicy.FilterSafeCandidates(selected, _engine.Families, _engine.CurrentProtectionRules());
                if (safeCandidates.Count != selected.Length)
                    _engine.DiagnosticLog.Info($"Deep release skipped {selected.Length - safeCandidates.Count} application(s) after the execution safety recheck.");
                if (safeCandidates.Count == 0 && services.Length == 0) return new(DeepReleaseCode.NoCandidates);
                session.CandidateCount = safeCandidates.Count;
                session.SelectedServices = services.Select(item => item.Service.Name).ToArray();
                var currentByKey = _engine.Families.GroupBy(family => family.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
                var targets = safeCandidates.SelectMany(candidate =>
                {
                    var relatedProcessIds = currentByKey.TryGetValue(candidate.Family.Key, out var currentFamily)
                        ? currentFamily.Processes.Select(process => process.ProcessId).ToHashSet()
                        : candidate.Family.Processes.Select(process => process.ProcessId).ToHashSet();
                    return candidate.Family.Processes.Select(process => new DeepReleaseTarget(process, relatedProcessIds));
                }).GroupBy(target => target.Process.ProcessId).Select(group => group.First()).ToArray();
                session.Started = true;
                var remaining = new List<DeepReleaseTarget>();
                foreach (var target in targets) if (DeepReleaseProcesses.Close(target)) remaining.Add(target);
                await DeepReleaseDelay(EnhancedSafetyBehavior.DeepReleaseGracePeriod(session.EnhancedSafety));
                foreach (var target in targets) if (DeepReleaseProcesses.IsRunning(target)) remaining.Add(target);
                session.Remaining = remaining.GroupBy(target => target.Process.ProcessId).Select(group => group.First()).ToArray();
                if (lease.Ending) return new(DeepReleaseCode.LeaseExpired);
                if (session.Remaining.Length > 0 && EnhancedSafetyBehavior.RequiresForceTerminationConfirmation(session.EnhancedSafety))
                    return new(DeepReleaseCode.NeedsForceTermination, lease.Id, EnhancedSafety: session.EnhancedSafety, RemainingCount: session.Remaining.Length);
                await FinishDeepReleaseAsync(session, force: true);
                return new(DeepReleaseCode.Completed);
            }
            catch (Exception exception)
            {
                _engine.DiagnosticLog.Warning("Deep release execution failed.", exception);
                return new(DeepReleaseCode.Failed);
            }
        }
    }

    public async Task<DeepReleaseResult> CompleteDeepReleaseAsync(string id, bool force)
    {
        var lease = FindLease(id);
        if (lease?.DeepRelease is not { Started: true, Completed: false } session || !lease.Operation.IsCompleted)
            return new(DeepReleaseCode.LeaseExpired);
        var operation = FinishDeepReleaseAsync(session, force);
        lease.Operation = operation;
        try { await operation; return new(DeepReleaseCode.Completed); }
        finally { await ReleaseBusyLeaseAsync(id); }
    }

    private async Task FinishDeepReleaseAsync(DeepReleaseSession session, bool force)
    {
        if (session.Completed) return;
        session.Completed = true;
        if (force)
            foreach (var target in session.Remaining)
            {
                if (_busyLease?.Ending == true) break;
                await Task.Run(() => DeepReleaseProcesses.Terminate(target));
            }
        var stoppedServices = 0;
        foreach (var name in session.SelectedServices)
        {
            var result = await Task.Run(() => (StopServiceOverride ?? _serviceManager.Stop)(name));
            if (result.Success) stoppedServices++;
            else _engine.DiagnosticLog.Warning($"Unable to stop service {result.ServiceName}: {result.Error}");
        }
        new RuntimeRunHooks(this).AddHistory("DeepReleaseHistoryFormat", session.CandidateCount, stoppedServices);
        await RefreshSnapshotAsync();
    }
}
