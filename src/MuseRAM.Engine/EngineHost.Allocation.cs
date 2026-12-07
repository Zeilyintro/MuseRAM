using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace MuseRAM.Engine;

public sealed partial class EngineHost
{
    private readonly EngineAllocationCounter _allocationCounter = new();
    internal Action<string>? AllocationPhaseCompleted { get; set; }

    private AllocationMeasurement MeasureAllocation(bool observe)
    {
        if (!_settings.DiagnosticDataCollectionEnabled)
        {
            _allocationCounter.Reset();
            return new AllocationMeasurement(this, observe, 0, null);
        }
        _allocationCounter.Start();
        return new AllocationMeasurement(this, observe, GC.GetTotalAllocatedBytes(), new PhaseCursor());
    }

    private sealed class PhaseCursor
    {
        internal long Started = GC.GetTotalAllocatedBytes();
    }

    private readonly struct AllocationMeasurement(EngineHost host, bool observe, long started, PhaseCursor? cursor) : IDisposable
    {
        public void Complete(string phase)
        {
            if (cursor is not null)
            {
                var current = GC.GetTotalAllocatedBytes();
                host._allocationCounter.AddPhase(phase, current - cursor.Started);
                cursor.Started = current;
            }
            host?.AllocationPhaseCompleted?.Invoke(phase);
        }

        public void Dispose()
        {
            if (cursor is null) return;
            host._allocationCounter.Add(observe, GC.GetTotalAllocatedBytes() - started);
            if (host._allocationCounter.TryReport(out var line)) host._diagnosticLog.Info(line);
        }
    }
}

internal sealed class EngineAllocationCounter
{
    private readonly Dictionary<string, long> _phases = new(StringComparer.Ordinal);
    private long _started;
    private long _allocated;
    private long _observe;
    private long _due;
    private int _observations;
    private int _gen0, _gen1, _gen2;

    internal void Reset()
    {
        _started = 0;
        _phases.Clear();
    }

    internal void AddPhase(string phase, long bytes) =>
        _phases[phase] = _phases.GetValueOrDefault(phase) + Math.Max(0, bytes);

    internal void Start()
    {
        if (_started != 0) return;
        _started = Stopwatch.GetTimestamp();
        _allocated = GC.GetTotalAllocatedBytes();
        _gen0 = GC.CollectionCount(0);
        _gen1 = GC.CollectionCount(1);
        _gen2 = GC.CollectionCount(2);
        _observe = _due = 0;
        _observations = 0;
    }

    internal void Add(bool observe, long bytes)
    {
        if (observe) { _observe += bytes; _observations++; }
        else _due += bytes;
    }

    internal bool TryReport(out string line, TimeSpan? elapsedForTest = null)
    {
        line = string.Empty;
        if (_started == 0 || (elapsedForTest ?? Stopwatch.GetElapsedTime(_started)).TotalSeconds < 60) return false;
        var total = GC.GetTotalAllocatedBytes() - _allocated;
        var memory = GC.GetGCMemoryInfo();
        var generations = memory.GenerationInfo;
        var loh = generations.Length > 3 ? generations[3].SizeAfterBytes : 0;
        var poh = generations.Length > 4 ? generations[4].SizeAfterBytes : 0;
        line = string.Create(CultureInfo.InvariantCulture,
            $"Engine allocation: interval 60 s, observations {_observations}, allocated {total / 1024} KB, observe {_observe / 1024} KB, due work {_due / 1024} KB, other {Math.Max(0, total - _observe - _due) / 1024} KB, gen0/1/2 +{GC.CollectionCount(0) - _gen0}/+{GC.CollectionCount(1) - _gen1}/+{GC.CollectionCount(2) - _gen2}, heap {memory.HeapSizeBytes / 1024} KB, committed {memory.TotalCommittedBytes / 1024} KB, loh {loh / 1024} KB, poh {poh / 1024} KB, jit methods {System.Runtime.JitInfo.GetCompiledMethodCount()}.");
        var ranking = new StringBuilder(line.TrimEnd('.'));
        ranking.Append(", top: ");
        var top = _phases.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).Take(5);
        var separator = "";
        foreach (var pair in top)
        {
            ranking.Append(separator).Append(pair.Key).Append(' ').Append((pair.Value / 1024).ToString(CultureInfo.InvariantCulture)).Append(" KB");
            separator = ", ";
        }
        if (separator.Length == 0) ranking.Append("none");
        line = ranking.Append('.').ToString();
        Reset();
        Start();
        return true;
    }
}
