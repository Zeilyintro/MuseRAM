using System.Windows.Threading;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App;

public partial class MainWindow
{
    private EngineClient? _engineClient;
    private EngineProtocolServer? _protocolServer;
    private bool _coreSnapshotRestored;

    private void InitializeEngineClient()
    {
        var context = new DispatcherSynchronizationContext(Dispatcher, DispatcherPriority.Background);
        var channel = new LoopbackEngineChannel(context);
        _protocolServer = new EngineProtocolServer(_engine, _runtime, channel);
        _engineClient = new EngineClient(channel, context);
        _engineClient.SnapshotReceived += ApplyCoreSnapshot;
        _engineClient.EventReceived += ApplyEngineEvent;
        _engineClient.ProcessSnapshotReceived += ApplyProcessSnapshot;
        _engineClient.Connect();
    }

    private void ApplyCoreSnapshot(EngineCoreSnapshot snapshot)
    {
        if (_exitRequested) return;
        AcceptSettings(snapshot.SettingsRevision, snapshot.Settings);
        ApplyBusyState(snapshot.IsBusy);
        if (!_coreSnapshotRestored)
        {
            _coreSnapshotRestored = true;
            RefreshLearningData();
            RefreshHistoryData();
            _state.LastResult = snapshot.LastResult is { } result
                ? FormatOptimizationResult(new EngineOptimizationResult(result.WorkingSetReductionBytes, result.NetAvailableBytes))
                : T(snapshot.LastResultFallbackKey);
            _state.RecentTrim = snapshot.RecentTrimBytes is { } recent ? FormatMetricBytes(recent)
                : snapshot.LastResultFallbackKey == "RuntimeNotRun" ? FormatMetricBytes(0) : "--";
            _state.BoostNetGain = snapshot.RecentNetGainBytes is { } gain ? FormatMetricBytes(gain)
                : snapshot.LastResultFallbackKey == "RuntimeNotRun" ? FormatMetricBytes(0) : "--";
            _state.CumulativeTrim = FormatMetricBytes(snapshot.CumulativeTrimBytes);
            _state.CumulativeNetGain = FormatMetricBytes(snapshot.CumulativeNetGainBytes);
        }
        UpdateSessionUptime();
        if (snapshot.TotalPhysicalBytes > 0 && snapshot.Reason is EngineSnapshotReason.Connected or EngineSnapshotReason.Observation or EngineSnapshotReason.MemorySample or EngineSnapshotReason.Optimization)
        {
            var memory = SnapshotMemory(snapshot);
            if (snapshot.Reason is EngineSnapshotReason.MemorySample or EngineSnapshotReason.Connected)
                UpdateTrayMemoryIcon(memory);
            if (snapshot.Reason == EngineSnapshotReason.Optimization) UpdateMetrics(snapshot);
            else UpdateMemoryMetricsIfDue(snapshot, force: snapshot.Reason == EngineSnapshotReason.Connected);
        }
    }

    private void ApplyInitialSettings(EngineCoreSnapshot snapshot)
    {
        _engineClient!.AcceptInitialSnapshot(snapshot);
        AcceptSettings(snapshot.SettingsRevision, snapshot.Settings);
    }

    private void AcceptSettings(long revision, LocalSettings settings) => _settingsView.Accept(revision, settings);

    private static MemorySnapshot SnapshotMemory(EngineCoreSnapshot snapshot) =>
        new(snapshot.TotalPhysicalBytes, snapshot.AvailablePhysicalBytes, snapshot.LoadPercent)
        {
            CommitLimitBytes = snapshot.CommitLimitBytes,
            AvailableCommitBytes = snapshot.CommitLimitBytes - snapshot.CommittedBytes
        };

    // Pure projection: same formatting and assignment order as the original UpdateMetrics.
    internal static void ProjectCoreMetrics(AppState state, EngineCoreSnapshot snapshot, ref ulong? previousAvailable)
    {
        if (previousAvailable.HasValue)
        {
            var change = checked((long)snapshot.AvailablePhysicalBytes - (long)previousAvailable.Value);
            state.MemoryChange = FormatMetricBytes(change);
        }
        previousAvailable = snapshot.AvailablePhysicalBytes;
        state.MemoryUsage = $"{snapshot.LoadPercent}%";
        state.MemoryLoadPercent = snapshot.LoadPercent;
        state.AvailableMemory = DisplayFormat.Bytes(snapshot.AvailablePhysicalBytes);
        state.UsedMemory = DisplayFormat.Bytes(snapshot.UsedPhysicalBytes);
        state.PhysicalMemorySummary = $"{DisplayFormat.Bytes(snapshot.UsedPhysicalBytes)} / {DisplayFormat.Bytes(snapshot.TotalPhysicalBytes)}";
        state.CommitLoadPercent = snapshot.CommitLoadPercent;
        state.TotalPhysicalBytes = snapshot.TotalPhysicalBytes;
        state.UsedPhysicalBytes = snapshot.UsedPhysicalBytes;
        state.CommittedMemorySummary = $"{DisplayFormat.Bytes(snapshot.CommittedBytes)} / {DisplayFormat.Bytes(snapshot.CommitLimitBytes)}";
        state.LastUpdated = snapshot.SampledAt.LocalDateTime.ToString("HH:mm:ss");
    }
}
