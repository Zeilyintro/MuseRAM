using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

// A separate test process keeps xUnit/reflection-baseline JSON caches out of the
// assembly and retention measurements. This is not the MuseRAM application entry.
internal static class EngineMemoryProbe
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2) return 2;
        AppContext.SetSwitch("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault", args[0] == "--baseline");
        try
        {
            if (args[0] == "--pixel-parity") return NativeTrayProbe.PixelParity();
            if (args[0] is "--native-tray" or "--old-tray") return NativeTrayProbe.Run(args[1], args[0] == "--old-tray");
            if (args[0] is "--baseline" or "--retention") return Retention(args[1], args[0] == "--baseline");
            if (args[0] != "--memory-probe") return 2;
            await Run(args[1]);
            var names = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name).Order().ToArray();
            foreach (var name in names) Console.WriteLine(name);
            var forbidden = new[] { "Microsoft.CSharp", "System.Linq.Expressions", "System.Reflection.Emit",
                "System.Reflection.Emit.Lightweight", "PresentationFramework", "PresentationCore", "WindowsBase", "System.Xaml", "System.Windows.Forms" };
            return names.Any(name => forbidden.Contains(name)) ? 3 : 0;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
    }

    private static int Retention(string directory, bool baseline)
    {
        var path = Path.Combine(directory, "learning.json");
        var data = EngineMemoryRound3Tests.Learning();
        var settings = EngineMemoryRound3Tests.Settings();
        var store = new BenefitLearningStore(path);
        var settingsStore = new LocalSettingsStore(Path.Combine(directory, "settings.json"));
        var original = new JsonSerializerOptions { WriteIndented = true };
        if (baseline)
        {
            store.Save(data.Records, data.DismissedSuggestionIds, data.FamilyStableRecords);
            using var stream = StreamingJson.OpenRead(path);
            data = JsonSerializer.Deserialize<BenefitLearningDocument>(stream, original)!;
        }
        if (baseline) JsonSerializer.Serialize(new BenefitLearningDocument(6, []), original);
        else store.Save([]);
        Collect();
        var before = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        if (baseline)
        {
            OriginalWrite(path, data, original);
            OriginalWrite(settingsStore.SettingsFile, settings, original);
        }
        else
        {
            store.Save(data.Records, data.DismissedSuggestionIds, data.FamilyStableRecords);
            settingsStore.Save(settings);
        }
        Collect();
        var written = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        if (baseline)
        {
            OriginalRead(path, original);
        }
        else
        {
            var loaded = store.LoadWithStatus();
            if (loaded.ErrorMessage is not null || loaded.Records.Count != 250) return 4;
            if (settingsStore.LoadWithStatus().ErrorMessage is not null) return 5;
            var merged = MuseRAM.Engine.Protocol.SettingsMergePatch.Apply(settings,
                MuseRAM.Engine.Protocol.SettingsMergePatch.Create(settings, settings.DeepClone()));
            if (merged.FirstBootStableReviewLaunches.Count != 300) return 6;
        }
        Collect();
        var after = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        Console.WriteLine($"{(baseline ? "Original" : "Streaming")}: file {new FileInfo(path).Length} bytes, LOH before {before}, after write {written}, after read {after}, delta {after - before} bytes.");
        GC.KeepAlive(data);
        GC.KeepAlive(settings);
        return !baseline && after - before > 256 * 1024 ? 7 : 0;
    }

    private static void Collect() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OriginalWrite<T>(string path, T value, JsonSerializerOptions options) =>
        File.WriteAllText(path, JsonSerializer.Serialize(value, options));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OriginalRead(string path, JsonSerializerOptions options)
    {
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        var records = node["Records"].Deserialize<List<ApplicationBenefitLearningRecord>>(options);
        GC.KeepAlive(records);
    }

    private static async Task Run(string directory)
    {
        // Load the real diagnostic engine assembly without executing its entry point.
        _ = typeof(EngineRoleHost).Assembly.GetName();
        if (JsonSerializer.IsReflectionEnabledByDefault) throw new InvalidOperationException("Reflection switch was not applied.");
        var host = new EngineHost("memory-probe", directory, () => Array.Empty<ProcessSnapshot>());
        host.ReadHealthCompositionForTest = () => null;
        var settings = host.TryUpdateSettings(value => value.RuntimeProgressPersistenceEnabled = true);
        if (!settings.Succeeded) throw settings.Error!;
        using var runtime = new EngineRuntime(host, new SynchronizationContext());
        await host.ObserveAsync(runtime);
        host.InsertActivityHistory(ActivityHistoryEntry.Create("test"));
        host.SaveActivityHistory();
        new BenefitLearningStore(Path.Combine(directory, "learning.json")).Save([]);
        var fake = new FakeTaskScheduler();
        var spec = StartupLaunchPolicy.CreateTaskSpec(@"C:\Apps\MuseRAM.exe", "S-1-5-21-123");
        StartupRegistration.RegisterTask(spec, () => fake);
        if (!StartupRegistration.IsTaskCurrent(spec, () => fake)) throw new InvalidOperationException("Task validation failed.");
        var snapshot = SyncItems.Capture(host.Settings, new SyncState(), DateTimeOffset.UtcNow,
            new KnownFolderMap(new Dictionary<string, string>()));
        if (!SyncStateStore.Save(directory, snapshot.State)) throw new IOException("Sync state save failed.");
        var merged = MuseRAM.Engine.Protocol.SettingsMergePatch.Apply(host.Settings,
            MuseRAM.Engine.Protocol.SettingsMergePatch.Create(host.Settings, host.Settings.DeepClone()));
        if (merged.SettingsVersion != SettingsSchema.CurrentVersion) throw new InvalidDataException();
    }
}

public sealed class EngineMemoryAssemblyTests
{
    [Fact]
    public async Task ObservingAndSavingWithReflectionDisabledDoesNotLoadDynamicOrWpfAssemblies() => await Probe("--memory-probe");

    [Theory]
    [InlineData("--baseline")]
    [InlineData("--retention")]
    public async Task RetentionIsMeasuredInAnIsolatedProcess(string mode) => await Probe(mode);

    private static async Task Probe(string mode)
    {
        var directory = Path.Combine(Path.GetTempPath(), "MuseRAM-assembly3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, "dotnet.exe");
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(EngineMemoryProbe).Assembly.Location);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(directory);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        var evidence = await stdout + await stderr;
        File.WriteAllText(Path.Combine(directory, "assemblies.txt"), evidence);
        Assert.True(process.ExitCode == 0, evidence);
        Assert.True(File.Exists(Path.Combine(directory, "settings.json")));
        if (mode == "--memory-probe") Assert.True(File.Exists(Path.Combine(directory, "history.json")));
        var destination = Environment.GetEnvironmentVariable("MUSERAM_ASSEMBLY_REPORT");
        if (destination is not null) File.WriteAllText(destination + "." + mode.TrimStart('-'), evidence);
    }
}
