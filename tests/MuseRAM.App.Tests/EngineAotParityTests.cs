using System.Collections;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class EngineAotParityTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
    private static KnownFolderMap Folders => new(new Dictionary<string, string> { ["%USERPROFILE%"] = @"C:\Users\A" });
    private static LocalSettings Sample()
    {
        // Reuse the comprehensive real-world settings fixture, without changing its contract tests.
        var sample = (LocalSettings)typeof(ConfigSyncTests).GetMethod("Sample", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null)!;
        sample.KeepInterfaceProcessWhenClosed = true;
        sample.HealthSeenIds = ["local-only"];
        return sample;
    }

    public static IEnumerable<object[]> Fields() => SyncCatalog.Fields.Where(f => f.IsSynced)
        .SelectMany(f => new[] { new object[] { f.PropertyName, false }, new object[] { f.PropertyName, true } });

    [Theory]
    [MemberData(nameof(Fields))]
    public void EveryFieldAndDeletionMatchReflection(string name, bool deleted)
    {
        var source = Sample();
        var baseline = ReflectionSyncItems.Capture(source, new SyncState { DeviceId = "remote" }, Now, Folders);
        var actual = SyncItems.Capture(source, new SyncState { DeviceId = "remote" }, Now, Folders);
        Assert.Equal(JsonSerializer.Serialize(baseline), JsonSerializer.Serialize(actual));
        var field = SyncCatalog.Fields.Single(f => f.PropertyName == name);
        var items = baseline.Items.Where(i => field.ItemPrefix is null ? i.Key == "setting:" + name : i.Key.StartsWith(field.ItemPrefix))
            .Select(i => deleted ? i with { Deleted = true, Value = null } : i).ToArray();
        Assert.NotEmpty(items);
        foreach (var mode in Enum.GetValues<SyncMergeMode>())
            Compare(deleted ? source : new LocalSettings(), items, mode);
    }

    [Theory]
    [InlineData(SyncMergeMode.Automatic)]
    [InlineData(SyncMergeMode.ImportFile)]
    public void ConflictsSortingAndMalformedReplacementsMatchReflection(SyncMergeMode mode)
    {
        var current = Sample();
        var remote = Sample();
        remote.CustomProfiles[0].Id = "new-profile"; // same name, distinct identity -> conflict
        remote.CustomStableStateSuppressionProfiles[0].Id = "new-stable";
        remote.ApplicationOptimizationRules![0].Id = "new-rule";
        var extra = CustomProfilePolicy.Create(OptimizationProfile.Lite, "Remote extra", 100);
        extra.Id = "a-extra";
        remote.CustomProfiles.Add(extra);
        var extraStable = CustomStableStateSuppressionProfilePolicy.Create(OptimizationProfile.Lite, "Remote stable", 100);
        extraStable.Id = "a-extra-stable";
        remote.CustomStableStateSuppressionProfiles.Add(extraStable);
        remote.ApplicationProtectionRules!.Add(new() { ApplicationExecutablePath = @"C:\Apps\extra.exe", ProtectEntireFamily = true });
        remote.CustomProfiles.Reverse();
        remote.CustomStableStateSuppressionProfiles.Reverse();
        remote.ApplicationOptimizationRules.Reverse();
        var items = ReflectionSyncItems.Capture(remote, new SyncState { DeviceId = "remote" }, Now, Folders).Items;
        Compare(current, items.Reverse().ToArray(), mode);
        Compare(current, items.Select(i => i with { Value = JsonSerializer.SerializeToElement(new { invalid = true }) }).ToArray(), mode);
        Compare(current, items.Where(i => i.Key.StartsWith("setting:")).Select(i => i with { Value = JsonSerializer.SerializeToElement(99999) }).ToArray(), mode);
    }

    private static void Compare(LocalSettings current, IReadOnlyList<SyncItem> remote, SyncMergeMode mode)
    {
        var local = ReflectionSyncItems.Capture(current, new SyncState { DeviceId = "local" }, Now.AddDays(-1), Folders).Items;
        var oldPlan = ReflectionSyncMerge.Plan(local, remote, mode);
        var newPlan = SyncMerge.Plan(local, remote, mode);
        var oldValue = ReflectionSyncMerge.Apply(current, oldPlan, Folders);
        var newValue = SyncMerge.Apply(current, newPlan, Folders);
        Assert.Equal(JsonSerializer.Serialize(oldValue), JsonSerializer.Serialize(newValue));
        Assert.Equal(JsonSerializer.Serialize(oldPlan), JsonSerializer.Serialize(newPlan));
        Assert.Equal(JsonSerializer.Serialize(ReflectionConfigRuntimeChanges.Compute(current, oldValue)),
            JsonSerializer.Serialize(ConfigRuntimeChanges.Compute(current, newValue)));
    }

    [Fact]
    public void EveryAccessorCopiesLikePropertyReflectionAndCreatesTypedLists()
    {
        var sample = Sample();
        var target = new LocalSettings();
        foreach (var field in SyncCatalog.Fields)
        {
            var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
            Assert.Equal(JsonSerializer.Serialize(property.GetValue(sample)), JsonSerializer.Serialize(field.Read(sample)));
            field.Write(target, field.Read(sample));
            Assert.Equal(JsonSerializer.Serialize(property.GetValue(sample)), JsonSerializer.Serialize(property.GetValue(target)));
            if (field.CreateList is not null) Assert.Equal(property.PropertyType, field.CreateList().GetType());
        }
        var oldRestore = Sample();
        var local = new LocalSettings { WindowWidth = 1234, HealthSeenIds = ["current"] };
        oldRestore.ApplicationProtectionRules = ApplicationProtectionSettings.Resolve(oldRestore).ToList();
        foreach (var field in SyncCatalog.Fields.Where(f => !f.IsSynced && f.PropertyName != nameof(LocalSettings.ProtectedPaths)))
        {
            var property = typeof(LocalSettings).GetProperty(field.PropertyName)!;
            property.SetValue(oldRestore, property.GetValue(local.DeepClone()));
        }
        Assert.Equal(JsonSerializer.Serialize(LocalSettingsStore.Normalize(oldRestore)),
            JsonSerializer.Serialize(ConfigSettingsTransfer.PrepareRestore(local, sample)));
    }

    [Fact]
    public void VariantLayoutAndValuesMatchAutomationAbi()
    {
        Assert.Equal(IntPtr.Size == 8 ? 24 : 16, Marshal.SizeOf<TaskVariant>());
        Assert.Equal(8, Marshal.OffsetOf<TaskVariant>(nameof(TaskVariant.Value)).ToInt32());
        Assert.Equal(0, TaskVariantMarshaller.ConvertToUnmanaged(null).Type);
        var missing = TaskVariantMarshaller.ConvertToUnmanaged(Missing.Value);
        Assert.Equal(10, missing.Type);
        Assert.Equal(unchecked((int)0x80020004), (int)missing.Value);
        var text = TaskVariantMarshaller.ConvertToUnmanaged("用户 <&>");
        try { Assert.Equal(8, text.Type); Assert.Equal("用户 <&>", Marshal.PtrToStringBSTR(text.Value)); }
        finally { TaskVariantMarshaller.Free(text); }
        Assert.Throws<ArgumentException>(() => TaskVariantMarshaller.ConvertToUnmanaged(1));
    }

    [Fact]
    public void SourceGeneratedMetadataPreservesAllMigrationTypeBytes()
    {
        var values = new object[] { StableStateSuppressionSettings.For(OptimizationProfile.Turbo),
            new[] { CustomStableStateSuppressionProfilePolicy.Create(OptimizationProfile.Lite, "中文 <&>", 0) },
            TimeSpan.FromMinutes(4), new List<string> { "中文", "<&>" },
            new List<ActivityHistoryEntry> { ActivityHistoryEntry.Create("key", ["中文", 1.25]) } };
        foreach (var value in values)
        {
            var expected = JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), new JsonSerializerOptions { WriteIndented = true });
            using var stream = new MemoryStream();
            StreamingJson.Write(stream, value, StorageJsonContext.Indented.GetTypeInfo(value.GetType())!);
            Assert.Equal(expected, stream.ToArray());
        }
    }

    [Fact]
    public void DesktopUnknownAndFailureSemanticsRemainTrue()
    {
        var fake = new Desktop();
        using var query = new VirtualDesktopWindowQuery(fake, fake);
        Assert.False(query.IsOnCurrentDesktopOrUnknown(123));
        fake.HResult = 1;
        Assert.True(query.IsOnCurrentDesktopOrUnknown(123));
        fake.Throw = true;
        Assert.True(query.IsOnCurrentDesktopOrUnknown(123));
        Assert.Equal(new nint[] { 123, 123, 123 }, fake.Windows);
    }

    private sealed class Desktop : VirtualDesktopWindowQuery.IVirtualDesktopManager
    {
        internal int HResult;
        internal bool Throw;
        internal List<nint> Windows = [];
        public int IsWindowOnCurrentVirtualDesktop(nint window, out bool current)
        { Windows.Add(window); if (Throw) throw new COMException(); current = false; return HResult; }
        public int GetWindowDesktopId(nint window, out Guid id) { id = default; throw new NotSupportedException(); }
        public int MoveWindowToDesktop(nint window, in Guid id) => throw new NotSupportedException();
    }
}
