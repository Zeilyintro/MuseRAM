using MuseRAM.Core;
using Xunit.Abstractions;

namespace MuseRAM.Core.Tests;

public sealed class ProcessQueryAllocationTests(ITestOutputHelper output)
{
    [Fact]
    public void NativeProcessQueryCanBeEstimatedWithoutDesktopEnumeration()
    {
        var query = new SystemProcessQuery();
        var entries = new List<SystemProcessQuery.Entry>();
        Assert.True(query.TryQuery(entries));
        var started = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) Assert.True(query.TryQuery(entries));
        var queryBytes = (GC.GetAllocatedBytesForCurrentThread() - started) / 20;
        // Fresh records remain necessary: callers may retain earlier captures.
        var template = new ProcessSnapshot(1, "sample", @"C:\Apps\sample.exe", null, 1024, 0, 0, false, false, true, 90, 1);
        var snapshotStart = GC.GetAllocatedBytesForCurrentThread();
        var snapshots = new ProcessSnapshot[600];
        for (var i = 0; i < snapshots.Length; i++) snapshots[i] = template with { ProcessId = i };
        var snapshotBytes = GC.GetAllocatedBytesForCurrentThread() - snapshotStart;
        GC.KeepAlive(snapshots);
        var line = $"Native query: {entries.Count} processes, {queryBytes / 1024d:F3} KB/query; 600 immutable snapshots + array: {snapshotBytes / 1024d:F3} KB.";
        output.WriteLine(line);
        var evidence = Environment.GetEnvironmentVariable("MUSERAM_ALLOCATION_REPORT");
        if (!string.IsNullOrEmpty(evidence)) File.WriteAllText(evidence + ".native", line);
        Assert.True(queryBytes < 256 * 1024);
        Assert.True(snapshotBytes < 256 * 1024);
    }
}
