using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class EngineHostTests
{
    [Fact]
    public void HostLivesInEngineWithoutUiFrameworkReferences()
    {
        var assembly = typeof(EngineHost).Assembly;
        Assert.Equal("MuseRAM.Engine", assembly.GetName().Name);
        var forbidden = new[] { "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms", "System.Xaml" };
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => forbidden.Contains(reference.Name));
    }

    [Fact]
    public async Task ObservationCallsHooksInOrderWithoutWritingUserData()
    {
        // No native window enumeration: that operation is unavailable in some test sandboxes.
        // The real memory reader and the entire observation pipeline still run.
        var directory = Path.Combine(Path.GetTempPath(), "museram-observation-" + Guid.NewGuid().ToString("N"));
        var host = new EngineHost("test", directory, () => Array.Empty<ProcessSnapshot>());
        host.Settings.IntelligentCandidateSelection = false;
        host.Settings.DiagnosticDataCollectionEnabled = false;
        var hooks = new RecordingHooks(host);

        var outcome = await host.ObserveAsync(hooks);

        Assert.True(outcome.MemorySnapshotAvailable);
        Assert.Empty(outcome.ApplicationRules);
        Assert.Equal(new[] { "families", "rules", "rebound", "learning", "retry" }, hooks.Calls);
        Assert.Empty(host.Families);
        Assert.True(host.CurrentMemory.TotalPhysicalBytes > 0);
        Assert.False(Directory.Exists(directory));
    }

    private sealed class RecordingHooks(EngineHost host) : IEngineObservationHooks
    {
        public List<string> Calls { get; } = new();
        public void AfterFamiliesCaptured(IReadOnlyList<ProcessSnapshot> processes)
        {
            Assert.Empty(processes);
            Assert.Empty(host.Families);
            Calls.Add("families");
        }
        public void AfterRuleStatesObserved() => Calls.Add("rules");
        public void AfterReboundHistoryObserved() => Calls.Add("rebound");
        public void AfterBenefitLearningObserved() => Calls.Add("learning");
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory)
        {
            Assert.Equal(host.CurrentMemory, memory);
            Calls.Add("retry");
        }
        public IReadOnlySet<string> CappedComponentKeys => throw new InvalidOperationException("Stable sampling is disabled.");
        public IReadOnlySet<string> FrozenComponentKeys => throw new InvalidOperationException("Stable sampling is disabled.");
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Stable sampling is disabled.");
        public TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Progress is not saved during observation.");
    }
}
