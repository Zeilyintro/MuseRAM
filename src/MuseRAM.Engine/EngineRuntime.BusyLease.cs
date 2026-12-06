using MuseRAM.Engine.Protocol;

namespace MuseRAM.Engine;

public sealed partial class EngineRuntime
{
    private BusyLease? _busyLease;

    private sealed class BusyLease(string reason)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Reason { get; } = reason;
        public Timer? Timer;
        public bool Ending;
        public Task Operation = Task.CompletedTask;
        public Task? Release;
        public DeepReleaseSession? DeepRelease;
    }

    public BusyLeaseResult AcquireBusyLease(string reason, TimeSpan maxDuration)
    {
        if (IsBusy || _shutdownRequested) return new(BusyLeaseCode.Busy);
        if (string.IsNullOrWhiteSpace(reason) || maxDuration <= TimeSpan.Zero || maxDuration.TotalMilliseconds > uint.MaxValue - 1)
            return new(BusyLeaseCode.InvalidRequest);
        var lease = new BusyLease(reason);
        _busyLease = lease;
        lease.Timer = new Timer(_ => _context.Post(async _ =>
        {
            if (_busyLease == lease) await ReleaseBusyLeaseAsync(lease.Id, "timeout");
        }, null), null, maxDuration, Timeout.InfiniteTimeSpan);
        SetBusy(true);
        return new(BusyLeaseCode.Acquired, lease.Id);
    }

    public Task ReleaseBusyLeaseAsync(string id) => ReleaseBusyLeaseAsync(id, null);

    private Task ReleaseBusyLeaseAsync(string id, string? automaticReason)
    {
        if (_busyLease is not { } lease || lease.Id != id) return Task.CompletedTask;
        if (lease.Release is not null) return lease.Release;
        lease.Ending = true;
        lease.Timer?.Dispose();
        return lease.Release = ReleaseAsync();

        async Task ReleaseAsync()
        {
            try
            {
                await lease.Operation;
                if (lease.DeepRelease is { Started: true, Completed: false } session)
                    await FinishDeepReleaseAsync(session, force: false);
            }
            catch (Exception exception) { _engine.DiagnosticLog.Warning("Busy lease cleanup failed.", exception); }
            finally
            {
                if (automaticReason is not null)
                    _engine.DiagnosticLog.Info($"Busy lease {lease.Id} ({lease.Reason}) released automatically: {automaticReason}.");
                if (_busyLease == lease) _busyLease = null;
                SetBusy(false);
                UpdateMonitoringInterval();
            }
        }
    }

    public Task ClientDisconnectedAsync() => _busyLease is { } lease
        ? ReleaseBusyLeaseAsync(lease.Id, "client disconnected") : Task.CompletedTask;

    private BusyLease? FindLease(string id) => _busyLease is { Ending: false } lease && lease.Id == id ? lease : null;
}
