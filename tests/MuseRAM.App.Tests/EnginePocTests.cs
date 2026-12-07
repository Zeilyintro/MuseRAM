using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class EnginePocTests
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    [Fact]
    public void EntryAndEntirePocSourceAvoidWpfTypes()
    {
        var paths = new[] { Path.Combine(Fixtures, "Program.cs") }
            .Concat(Directory.GetFiles(Path.Combine(Fixtures, "EnginePoc"), "*.cs"));
        foreach (var path in paths)
        {
            var code = File.ReadAllText(path);
            Assert.False(Regex.IsMatch(code, @"\bSystem\.Windows\.(?!Forms\b)"), path);
            Assert.False(Regex.IsMatch(code, @"\bDispatcher\b"), path);
            // The namespace and the generated entry name string are not type references.
            code = code.Replace("namespace MuseRAM.App;", "").Replace("\".App\"", "");
            Assert.False(Regex.IsMatch(code, @"\b(App|MainWindow)\b"), path);
        }
    }

    [Theory]
    [InlineData("TrayIconHost.cs")]
    [InlineData("TrayMemoryIcon.cs")]
    [InlineData("UiLocalization.cs")]
    [InlineData("ActivityHistoryText.cs")]
    public void ReusedAppTypesLiveInFilesWithoutWpfReferences(string file)
    {
        var code = File.ReadAllText(Path.Combine(Fixtures, file));
        Assert.DoesNotMatch(@"\bSystem\.Windows\.(?!Forms\b)", code);
        Assert.DoesNotMatch(@"\bDispatcher\b", code);
    }

    [Fact]
    public void EntryPreservesGeneratedStartupBehindNonInlinedBoundary()
    {
        var type = typeof(UiTextCatalog).Assembly.GetType("MuseRAM.App.Program", throwOnError: true)!;
        var entry = type.Assembly.EntryPoint!;
        Assert.Equal(type, entry.DeclaringType);
        Assert.NotNull(entry.GetCustomAttribute<STAThreadAttribute>());
        var boundary = type.GetMethod("RunWpf", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.True((boundary.MethodImplementationFlags & MethodImplAttributes.NoInlining) != 0);
        var code = File.ReadAllText(Path.Combine(Fixtures, "Program.cs"));
        Assert.Contains("entry.CreateDelegate<Action>()();", code);
        Assert.Contains("return Environment.ExitCode;", code);
        Assert.Contains("GetMethod(\"Main\"", code);
        var app = File.ReadAllText(Path.Combine(Fixtures, "App.xaml.cs"));
        var names = File.ReadAllText(Path.Combine(Fixtures, "EngineRole", "ProcessInstanceNames.cs"));
        var role = File.ReadAllText(Path.Combine(Fixtures, "EngineRole", "EngineRoleHost.cs"));
        // The engine role keeps the original mutex name, so it also excludes older single-process builds;
        // the interface uses its own derived mutex.
        Assert.Contains("new SingleInstanceGuard(ProcessInstanceNames.SingleInstanceMutexName)", role);
        Assert.Contains("new SingleInstanceGuard(ProcessInstanceNames.InterfaceMutexName)", app);
        Assert.Contains(@"Local\MuseRAM.9F099702-2E27-47BE-93A8-B538DC2E57F4", names);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    public void HeadlessHookTextMatchesWindowCatalogAndFormatting(string languageCode)
    {
        // The engine no longer asks a host for text: it emits codes plus arguments. Rule skip codes are
        // localized with the window catalog; skip summaries come from the engine's history text table.
        var language = UiLanguageCatalog.FromCode(languageCode);
        var texts = UiTextCatalog.For(language);
        var cases = new (string Key, object?[] Args)[]
        {
            ("SkipReasonForeground", Array.Empty<object?>()),
            ("SkipReasonVisibleWindow", Array.Empty<object?>()),
            ("SkipReasonIdentity", Array.Empty<object?>()),
            ("ApplicationRuleSkipProtected", Array.Empty<object?>()),
            ("ApplicationRuleSkipDelay", Array.Empty<object?>()),
            ("ApplicationRuleSkipCooldown", Array.Empty<object?>()),
            ("ApplicationRuleSkipFormat", new object?[] { "sample" }),
            ("ApplicationRuleStatusFormat", new object?[] { "rule", "target", "next" })
        };
        foreach (var (key, args) in cases)
        {
            Assert.True(texts.ContainsKey(key), $"Unknown test key: {key}");
            var expected = args.Length == 0 ? texts[key] : string.Format(texts[key], args);
            Assert.Equal(expected, EngineRuleText.FormatSkip(key, args.Select(arg => arg!.ToString()!).ToArray(), legacy: null, language));
        }
        Assert.Equal(texts["SkipReasonForeground"], RunHistoryText.SummarizeSkipReasons(new[] { "应用已切换到前台：test" }, language));
        Assert.Equal(texts["SkipReasonVisibleWindow"], RunHistoryText.SummarizeSkipReasons(new[] { "应用已有可见或最小化窗口：test" }, language));
        Assert.Equal(texts["SkipReasonIdentity"], RunHistoryText.SummarizeSkipReasons(new[] { "PID 已属于另一个进程" }, language));
        Assert.Null(RunHistoryText.SummarizeSkipReasons(Array.Empty<string>(), language));

        var window = File.ReadAllText(Path.Combine(Fixtures, "MainWindow.xaml.cs"));
        // C2c: the catalog is published as one merged dictionary instead of key by key.
        Assert.Contains("_languageResources.Apply(SharedResources, language);", window);
        Assert.Contains("private string TF(string key, params object?[] values) => string.Format(T(key), values);", window);
    }

    [Fact]
    public void SharedProgressRestoresMetricsInOriginalOrderAndRetainsOptionalReadings()
    {
        var engine = new EngineHost("test", Path.Combine(Path.GetTempPath(), "museram-poc-progress-" + Guid.NewGuid().ToString("N")));
        var now = DateTimeOffset.UtcNow;
        var progress = new RuntimeProgressDocument(RuntimeProgressStore.CurrentSchemaVersion, now,
            30, 40, 50, 100, -20, 60, -10, Array.Empty<RuntimeActivityProgress>(),
            Array.Empty<RuntimeTrimProgress>(), Array.Empty<ApplicationBackoffProgress>(), SessionUptimeSeconds: 900);
        var restored = TimeSpan.Zero;
        var metrics = new List<(string, long)>();

        engine.LoadRuntimeProgress(progress, now, ref restored, (key, value) => metrics.Add((key, value)));

        Assert.Equal(TimeSpan.FromSeconds(900), restored);
        Assert.Equal(now.AddSeconds(-30), engine.ScheduledOptimizationAnchor);
        Assert.Equal(now.AddSeconds(-40), engine.LastSuccessfulOptimizationAt);
        Assert.Equal(now.AddSeconds(-50), engine.AutomaticOptimizationSafetyAnchor);
        Assert.Equal(new[] { ("RecentTrim", 60L), ("BoostNetGain", -10L), ("CumulativeTrim", 100L), ("CumulativeNetGain", -20L) }, metrics);
        metrics.Clear();
        engine.LoadRuntimeProgress(progress with { RecentTrimBytes = null, RecentNetGainBytes = null }, now,
            ref restored, (key, value) => metrics.Add((key, value)));
        Assert.Equal(60, engine.RecentTrimBytes);
        Assert.Equal(-10, engine.RecentNetGainBytes);
        Assert.Equal(new[] { ("CumulativeTrim", 100L), ("CumulativeNetGain", -20L) }, metrics);
    }

    [Fact]
    public void SharedHistoryKeepsNewestThirtyEntriesAndPersistsOriginalFormat()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-poc-history-" + Guid.NewGuid().ToString("N"));
        var engine = new EngineHost("test", directory);
        var path = Path.Combine(directory, "history.json");
        try
        {
            for (var i = 0; i < 35; i++) engine.InsertActivityHistory(ActivityHistoryEntry.Create("HistoryProfileFormat", new object?[] { i }));
            engine.SaveActivityHistory();
            var loaded = new ActivityHistoryStore(path).Load();
            Assert.Equal(30, loaded.Count);
            Assert.Equal(engine.ActivityHistory.Select(entry => entry.Format(UiLanguage.English)),
                loaded.Select(entry => entry.Format(UiLanguage.English)));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
