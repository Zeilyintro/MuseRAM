using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class EngineAssemblyTests
{
    [Fact]
    public void EngineDoesNotReferenceUiFrameworks()
    {
        var assembly = typeof(LocalSettingsStore).Assembly;
        Assert.Equal("MuseRAM.Engine", assembly.GetName().Name);
        Assert.Equal(typeof(MainWindow).Assembly.GetName().Version, AppVersion.Current);
        // Exported config files record the version of the assembly holding LocalSettings.
        Assert.Equal(typeof(MainWindow).Assembly.GetName().Version, assembly.GetName().Version);
        Assert.Equal(AppVersion.Current.ToString(), new SyncDocument().AppVersion);
        var forbidden = new[] { "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms", "System.Xaml" };
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => forbidden.Contains(reference.Name));
    }

    [Fact]
    public void FrozenProcessesRoundTripAndEmptySaveDeletesFile()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "frozen-processes.json");
        try
        {
            var store = new FrozenProcessStore(directory);
            Assert.False(store.Exists);
            Assert.Empty(store.Load());
            var records = new[] { new FrozenProcessIdentity(123, 456), new FrozenProcessIdentity(789, 101112) };
            store.Save(records);
            Assert.True(File.Exists(path));
            Assert.Equal("[{\"ProcessId\":123,\"StartTimeFileTimeUtc\":456},{\"ProcessId\":789,\"StartTimeFileTimeUtc\":101112}]", File.ReadAllText(path));
            Assert.Equal(records, store.Load());
            store.Save(Array.Empty<FrozenProcessIdentity>());
            Assert.False(File.Exists(path));
            Assert.Empty(store.Load());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public void MemoryCapsRoundTripAndEmptySaveDeletesFile()
    {
        var directory = CreateDirectory();
        var path = Path.Combine(directory, "memory-caps.json");
        try
        {
            var store = new MemoryCapStore(directory);
            Assert.False(store.Exists);
            Assert.Empty(store.Load());
            var records = new[] { new PersistedMemoryCap(123, 456), new PersistedMemoryCap(789, 101112) };
            store.Save(records);
            Assert.True(File.Exists(path));
            Assert.Equal("[{\"ProcessId\":123,\"StartTimeFileTimeUtc\":456},{\"ProcessId\":789,\"StartTimeFileTimeUtc\":101112}]", File.ReadAllText(path));
            Assert.Equal(records, store.Load());
            store.Save(Array.Empty<PersistedMemoryCap>());
            Assert.False(File.Exists(path));
            Assert.Empty(store.Load());
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "museram-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
