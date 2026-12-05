using System.Reflection;
using MuseRAM.Core;

namespace MuseRAM.Core.Tests;

public sealed class AllocationCachingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private const long MiB = 1024 * 1024;

    [Theory]
    [InlineData(@"C:\Vendor\Product", true)]
    [InlineData(@"\\server\share\Suite", true)]
    [InlineData(@" \\server\share\Suite", false)]
    [InlineData(@"C:\Vendor\Product ", false)]
    [InlineData(@" C:\Vendor\Product", false)]
    [InlineData(@"Vendor\Product", false)]
    [InlineData(@"\Vendor\Product", false)]
    [InlineData(@"C:Vendor", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyPathsThatAreFullyQualifiedAsWrittenAreCached(string? path, bool cacheable) =>
        Assert.Equal(cacheable, IdentityCachePaths.CanCache(path));

    [Fact]
    public void PackageAndVersionedDirectoryIdentitiesMatchFixedBaselineValues()
    {
        Assert.True(InstalledApplicationIdentity.TryResolveWindowsPackage(
            @"C:\Program Files\WindowsApps\Contoso.Editor_1.2.3.4_x64__publisher\app\Editor.exe", out var package));
        Assert.Equal("package:contoso.editor_publisher", package.FamilyKey);
        Assert.Equal(@"C:\Program Files\WindowsApps\Contoso.Editor_1.2.3.4_x64__publisher", package.PackageRootDirectory);
        Assert.Equal(@"app\editor.exe", package.RelativeExecutablePath);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(InstalledApplicationIdentity.TryResolveVersionedDirectory(
                @"F:\Tools\Editor\app-1.2.3\Editor.exe", out var versioned));
            Assert.Equal(@"directory:f:\tools\editor", versioned.FamilyKey);
            Assert.Equal(@"F:\Tools\Editor", versioned.RootDirectory);
            Assert.Equal("editor.exe", versioned.RelativeExecutablePath);
        }
        Assert.False(InstalledApplicationIdentity.TryResolveVersionedDirectory(@"F:\Tools\Editor\bin\Editor.exe", out _));
    }

    [Fact]
    public void PathCacheMissesAndHitsMatchUncachedResultsIncludingOriginalCasing()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string?[] paths =
        [
            @"C:\Program Files\WindowsApps\Contoso.Editor_1.2.3.4_x64__publisher\app\Editor.exe",
            @"C:\Users\User\AppData\Local\Editor\app-1.2.3\Editor.exe",
            Path.Combine(programFiles, "editor.exe"), Path.Combine(windows, "editor.exe"),
            @"F:\Apps\Suite\Editor.exe", @"f:\apps\suite\EDITOR.EXE",
            @"F:\Apps\Suite\app-preview\Editor.exe", "relative\\editor.exe", "", null,
            "  F:\\Apps\\Suite\\editor.exe  ", "F:\\bad\0\\editor.exe"
        ];
        foreach (var path in paths)
        {
            var expectedPackage = ResolveCore<WindowsPackageApplicationIdentity>("TryResolveWindowsPackageCore", path);
            var expectedVersion = ResolveCore<VersionedDirectoryApplicationIdentity>("TryResolveVersionedDirectoryCore", path);
            var expectedFamily = Call(typeof(ApplicationFamilyGrouper), "IdentityFromPathCore", path);
            var expectedComponent = Call(typeof(ApplicationComponentIdentity), "ForExecutableCore", "Suite", path);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert.Equal(expectedPackage.Success, InstalledApplicationIdentity.TryResolveWindowsPackage(path, out var package));
                Assert.Equal(expectedPackage.Identity, package);
                Assert.Equal(expectedVersion.Success, InstalledApplicationIdentity.TryResolveVersionedDirectory(path, out var version));
                Assert.Equal(expectedVersion.Identity, version);
                Assert.Equal(expectedFamily, Call(typeof(ApplicationFamilyGrouper), "IdentityFromPath", path));
                Assert.Equal(expectedComponent, ApplicationComponentIdentity.ForExecutable("Suite", path));
            }
        }
        Assert.NotEqual(ApplicationComponentIdentity.ForExecutable("Suite", paths[4]),
            ApplicationComponentIdentity.ForExecutable("suite", paths[4]));
        Assert.True(InstalledApplicationIdentity.TryResolveWindowsPackage(paths[0], out var knownPackage));
        Assert.Equal("package:contoso.editor_publisher", knownPackage.FamilyKey);
        Assert.Equal(@"app\editor.exe", knownPackage.RelativeExecutablePath);
        Assert.True(InstalledApplicationIdentity.TryResolveVersionedDirectory(paths[1], out var knownVersion));
        Assert.Equal(@"directory:c:\users\user\appdata\local\editor", knownVersion.FamilyKey);
        Assert.Equal("editor.exe", knownVersion.RelativeExecutablePath);
        Assert.Equal("path:" + Path.Combine(programFiles, "editor.exe").ToLowerInvariant(),
            Assert.Single(ApplicationFamilyGrouper.Group([Process(1, paths[2])])).Key);
        Assert.Equal("path:" + Path.Combine(windows, "editor.exe").ToLowerInvariant(),
            Assert.Single(ApplicationFamilyGrouper.Group([Process(1, paths[3])])).Key);
    }

    [Fact]
    public void DirectoryCacheHitsMatchUncachedResultsAndKeepOrderedPairCasing()
    {
        string[] directories =
        [
            @"F:\Apps\Suite\bin", @"f:\apps\suite\BIN", @"F:\Apps\Other", @"F:\",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "relative\\directory"
        ];
        foreach (var left in directories)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert.Equal(Call(typeof(ProtectionRules), "IsSpecificProductDirectoryCore", left),
                    Call(typeof(ProtectionRules), "IsSpecificProductDirectory", left));
                Assert.Equal(Call(typeof(ApplicationFamilyGrouper), "IsSharedDirectoryCore", left),
                    Call(typeof(ApplicationFamilyGrouper), "IsSharedDirectory", left));
                foreach (var right in directories)
                    Assert.Equal(Call(typeof(ProtectionRules), "CommonDirectoryCore", left, right),
                        Call(typeof(ProtectionRules), "CommonDirectory", left, right));
            }
        }
    }

    [Fact]
    public void AllPathCachesStayBoundedAndResolveCorrectlyAfterEviction()
    {
        for (var index = 0; index < BoundedIdentityCache<string, bool>.Capacity + 20; index++)
        {
            var root = $@"F:\AllocationCacheTests\Product{index}";
            var path = root + @"\app-1.2.3\editor.exe";
            Assert.False(InstalledApplicationIdentity.TryResolveWindowsPackage(path, out _));
            Assert.True(InstalledApplicationIdentity.TryResolveVersionedDirectory(path, out var version));
            Assert.Equal(root, version.RootDirectory);
            Assert.Equal("test|component:versioned:editor.exe", ApplicationComponentIdentity.ForExecutable("test", path));
            Assert.NotNull(Call(typeof(ApplicationFamilyGrouper), "IdentityFromPath", path));
            Assert.Equal(false, Call(typeof(ApplicationFamilyGrouper), "IsSharedDirectory", root));
            Assert.Equal(root, Call(typeof(ProtectionRules), "CommonDirectory", root, root + @"\bin"));
            Assert.Equal(true, Call(typeof(ProtectionRules), "IsSpecificProductDirectory", root));
            AssertCacheBounds();
        }
        PathCacheMissesAndHitsMatchUncachedResultsIncludingOriginalCasing();
        DirectoryCacheHitsMatchUncachedResultsAndKeepOrderedPairCasing();
    }

    [Fact]
    public void BoundedCacheIsSafeDuringConcurrentHitsMissesAndEvictions()
    {
        var cache = new BoundedIdentityCache<string, string>();
        var calls = 0;
        Parallel.For(0, 100, _ => Assert.Equal("one", cache.GetOrAdd("one", key =>
        {
            Interlocked.Increment(ref calls);
            return key;
        })));
        Assert.Equal(1, calls);
        Parallel.For(0, 10000, index =>
        {
            var key = index.ToString();
            Assert.Equal(key, cache.GetOrAdd(key, static value => value));
            Assert.InRange(cache.Count, 1, BoundedIdentityCache<string, string>.Capacity);
        });
    }

    [Fact]
    public void ComponentGroupsKeepFirstKeySpellingGroupOrderAndProcessOrder()
    {
        var family = Family("Suite",
            Process(1, @"F:\Suite\B.exe"), Process(2, @"F:\Suite\A.exe"),
            Process(3, @"f:\suite\b.EXE"), Process(4, null));
        var groups = ApplicationComponentIdentity.GroupProcesses(family);
        Assert.Equal(new[] { @"Suite|component:F:\Suite\B.exe", @"Suite|component:F:\Suite\A.exe", "Suite" }, groups.Keys);
        Assert.Equal(new[] { 1, 3 }, groups.Values.ElementAt(0).Select(process => process.ProcessId));
        Assert.Equal(new[] { 2 }, groups.Values.ElementAt(1).Select(process => process.ProcessId));
        Assert.Equal(new[] { 4 }, groups.Values.ElementAt(2).Select(process => process.ProcessId));
    }

    [Fact]
    public void WorkingTasksKeepTreeOrderFirstPidAndGraceBoundary()
    {
        var launcher = Process(101, @"F:\Launcher\launcher.exe") with { StartTimeFileTimeUtc = 1 };
        var shell = Process(102, @"F:\Shell\bash.exe", 101) with { Name = "bash.exe", StartTimeFileTimeUtc = 2 };
        var worker = Process(103, @"F:\Worker\python.exe", 102) with { StartTimeFileTimeUtc = 3 };
        var child = Process(104, @"F:\Child\ffmpeg.exe", 103) with { StartTimeFileTimeUtc = 4, CpuPercent = 2 };
        ProcessFamilySnapshot[] families =
        [Family("launcher", launcher), Family("shell", shell), Family("worker", worker), Family("child", child),
            Family("duplicate", child with { ParentProcessId = null, StartTimeFileTimeUtc = 5 })];
        var tracker = new TaskActivityTracker();
        tracker.Observe(families, Now);
        Assert.Equal(new[] { 104, 103, 102 }, tracker.WorkingTaskProcessIds(families, Now).ToArray());
        Assert.Empty(tracker.WorkingTaskProcessIds(families, Now + TaskActivityTracker.TaskIdleGrace));
        tracker.Observe([Family("reused", child with { StartTimeFileTimeUtc = 99, CpuPercent = 0 })], Now);
        Assert.Empty(tracker.WorkingTaskProcessIds(families, Now));
    }

    [Fact]
    public void PlanKeepsCandidateTieOrderTargetPartitionAndSortedExclusionReasons()
    {
        var protectedProcess = Process(10, @"F:\Suite\protected.exe");
        var busy = Process(11, @"F:\Suite\busy.exe") with { CpuPercent = 20, IoBytesPerSecond = 8 * MiB };
        var cooled = Process(12, @"F:\Suite\cooled.exe");
        var overridden = Process(13, @"F:\Suite\override.exe");
        var normal = Process(14, @"F:\Suite\normal.exe");
        ProcessFamilySnapshot[] families =
        [Family("z", Process(20, @"F:\Z\z.exe")), Family("suite", protectedProcess, overridden, normal, busy, cooled),
            Family("a", Process(21, @"F:\A\a.exe"))];
        var settings = Settings();
        var protection = new ProtectionRules([protectedProcess.ExecutablePath!], protectRelatedProcesses: false);
        var plan = new OptimizationPlanner().CreatePlan(new MemorySnapshot(1, 1, 0), families, settings, protection,
            new Dictionary<int, DateTimeOffset> { [12] = Now }, Now, manual: false,
            automaticThresholdOverrides: [new("override", "suite", new HashSet<int> { 13 }, MiB)]);
        Assert.Equal(new[] { "suite", "a", "z" }, plan.Candidates.Select(candidate => candidate.Family.Key));
        Assert.Equal(new[] { 14, 13 }, plan.Candidates[0].TargetProcesses.Select(process => process.ProcessId));
        Assert.Equal(new[] { "z", "suite", "a" }, plan.CandidateEvaluations.Select(evaluation => evaluation.FamilyKey));
        var evaluation = plan.CandidateEvaluations[1];
        Assert.Equal(new[] { 14, 13 }, evaluation.TargetProcessIds);
        Assert.Equal(new[] { CandidateExclusionReason.Protected, CandidateExclusionReason.CurrentCpuActivity,
            CandidateExclusionReason.CurrentIoActivity, CandidateExclusionReason.ProcessCooldown },
            evaluation.ExclusionReasons);
    }

    [Fact]
    public void PlanChecksFirstComponentSpellingEvenWithCaseSensitiveBlockSet()
    {
        var family = Family("suite", Process(1, @"F:\Suite\App.exe"), Process(2, @"f:\suite\APP.EXE"));
        var secondKey = ApplicationComponentIdentity.ForProcess(family.Key, family.Processes[1]);
        var plan = new OptimizationPlanner().CreatePlan(new MemorySnapshot(1, 1, 0), [family], Settings(),
            new ProtectionRules(), new Dictionary<int, DateTimeOffset>(), Now, manual: false,
            automaticBackoffComponents: new HashSet<string>(StringComparer.Ordinal) { secondKey });
        var candidate = Assert.Single(plan.Candidates);
        Assert.Equal(new[] { 1 }, candidate.TargetProcesses.Select(process => process.ProcessId));
        Assert.Equal(new[] { CandidateExclusionReason.AutomaticBackoff }, plan.CandidateEvaluations[0].ExclusionReasons);
    }

    private static OptimizationSettings Settings() => OptimizationSettings.For(OptimizationProfile.Turbo) with
    {
        IgnoreMemoryPressureThreshold = true, MinimumFamilyWorkingSetBytes = 0, MinimumProcessWorkingSetBytes = 0,
        VisibleWindowIdleDelay = TimeSpan.Zero, MaxApplications = 0
    };

    private static ProcessSnapshot Process(int id, string? path, int? parent = null) => new(
        id, path is null ? "unknown" : Path.GetFileName(path), path, parent, 100 * MiB, 0, 0, false, false, true, 90,
        StartTimeFileTimeUtc: id);

    private static ProcessFamilySnapshot Family(string key, params ProcessSnapshot[] processes) => new(key, key, null, processes);

    private static object? Call(Type type, string method, params object?[] arguments) =>
        type.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, arguments);

    private static (bool Success, T Identity) ResolveCore<T>(string method, string? path) where T : struct
    {
        object?[] arguments = [path, null];
        var success = (bool)Call(typeof(InstalledApplicationIdentity), method, arguments)!;
        return (success, (T)arguments[1]!);
    }

    private static void AssertCacheBounds()
    {
        foreach (var type in new[] { typeof(InstalledApplicationIdentity), typeof(ApplicationComponentIdentity),
                     typeof(ApplicationFamilyGrouper), typeof(ProtectionRules) })
            foreach (var field in type.GetFields(BindingFlags.NonPublic | BindingFlags.Static))
                if (field.FieldType.IsGenericType && field.FieldType.GetGenericTypeDefinition() == typeof(BoundedIdentityCache<,>))
                {
                    var cache = field.GetValue(null)!;
                    var count = (int)field.FieldType.GetProperty("Count", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
                    Assert.InRange(count, 0, BoundedIdentityCache<string, bool>.Capacity);
                }
    }
}
