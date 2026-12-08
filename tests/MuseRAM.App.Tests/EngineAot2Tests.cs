using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class EngineAot2Tests
{
    [Theory]
    [InlineData("")]
    [InlineData("--background")]
    [InlineData("--ui")]
    public void EngineEntryDefaultsToEngine(string arg)
    {
        var called = false;
        Assert.Equal(37, EngineProgram.Run([arg], _ => { called = true; return 37; },
            _ => throw new Exception("update"), _ => throw new Exception("log"), _ => throw new Exception("dialog")));
        Assert.True(called);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateEntryPrioritizesCompletionAndRoutesFailuresToNativePresenter(bool succeeds)
    {
        string? message = null;
        Exception? logged = null;
        var exit = EngineProgram.Run(["--apply-update", "--ui"], _ => throw new Exception("engine"),
            _ => Task.FromResult(succeeds), e => logged = e, text => message = text);
        Assert.Equal(succeeds ? 0 : 1, exit);
        if (succeeds) { Assert.Null(logged); Assert.Null(message); }
        else { Assert.Equal("更新启动参数无效。", message); Assert.IsType<InvalidOperationException>(logged); }
    }

    [Theory]
    [InlineData("", "Engine")]
    [InlineData("--apply-update", "Engine")]
    [InlineData("--ui", "Interface")]
    public void InterfaceEntrySelectsItsOwnRole(string arg, string expected) =>
        Assert.Equal(expected, Program.SelectRole([arg]).ToString());

    [Fact]
    public void DirectInterfaceLaunchStartsEngineWithoutArgumentsAndReportsMissingEngine()
    {
        using var fixture = new PayloadFixture();
        Assert.Equal(1, Program.ForwardToEngine(_ => throw new Exception("should not start"),
            e => Assert.IsType<FileNotFoundException>(e), fixture.Directory));
        var engine = Path.Combine(fixture.Directory, "MuseRAM.exe");
        File.WriteAllText(engine, "test");
        try
        {
            Assert.Equal(0, Program.ForwardToEngine(info =>
            {
                Assert.Equal(engine, info.FileName);
                Assert.Empty(info.ArgumentList);
                return true;
            }, _ => throw new Exception("failure"), fixture.Directory));
        }
        finally { File.Delete(engine); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("longer previous payload")]
    [InlineData("xxxx")]
    public void MissingLengthAndHashMismatchAreReplaced(string? previous)
    {
        using var fixture = new PayloadFixture();
        if (previous is not null) File.WriteAllText(fixture.Target, previous);
        Assert.Equal(fixture.Target, fixture.Extract());
        Assert.Equal("data", File.ReadAllText(fixture.Target));
    }

    [Fact]
    public void RuntimeBaseDirectoryWithTrailingSeparatorIsAccepted()
    {
        using var fixture = new PayloadFixture();
        fixture.Extract(trailingSeparator: true);
        Assert.Equal("data", File.ReadAllText(fixture.Target));
    }

    [Fact]
    public void MatchingPayloadIsNotRewritten()
    {
        using var fixture = new PayloadFixture();
        fixture.Extract();
        var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(fixture.Target, time);
        fixture.Extract(new ReadOnlyOperations());
        Assert.Equal(time, File.GetLastWriteTimeUtc(fixture.Target));
    }

    [Fact]
    public void OccupiedTargetIsRenamedAndNextLaunchCleansOld()
    {
        using var fixture = new PayloadFixture();
        File.WriteAllText(fixture.Target, "old");
        using (var occupied = new FileStream(fixture.Target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
        {
            fixture.Extract();
            Assert.Equal("old", File.ReadAllText(fixture.Target + ".old"));
            Assert.Equal("data", File.ReadAllText(fixture.Target));
        }
        fixture.Extract();
        Assert.False(File.Exists(fixture.Target + ".old"));
    }

    [Fact]
    public void UnwritableDestinationFailsWithoutChangingExistingFile()
    {
        using var fixture = new PayloadFixture();
        File.WriteAllText(fixture.Target, "old");
        Assert.Throws<UnauthorizedAccessException>(() => fixture.Extract(new ReadOnlyOperations()));
        Assert.Equal("old", File.ReadAllText(fixture.Target));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{")]
    [InlineData("{\"Format\":2,\"Files\":[]}")]
    [InlineData("{\"Format\":1,\"Files\":[{\"Path\":\"../escape\",\"Length\":4,\"Sha256\":\"AAAA\"}]}")]
    public void CorruptManifestFailsBeforeWriting(string json)
    {
        using var fixture = new PayloadFixture();
        fixture.Manifest = json;
        Assert.ThrowsAny<Exception>(() => fixture.Extract());
        Assert.False(File.Exists(fixture.Target));
    }

    [Fact]
    public void CorruptArchiveHashIsRejected()
    {
        using var fixture = new PayloadFixture();
        fixture.Manifest = fixture.Manifest.Replace(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("data"))), new string('0', 64));
        Assert.Throws<InvalidDataException>(() => fixture.Extract());
        Assert.False(File.Exists(fixture.Target));
    }

    [Fact]
    public void DevelopmentModeRequiresExistingInterfaceAndNoPackage()
    {
        using var fixture = new PayloadFixture();
        Assert.Throws<FileNotFoundException>(() => InterfacePayload.EnsureAvailable(fixture.Directory, null, null, new()));
        File.WriteAllText(fixture.Target, "developer build");
        Assert.Equal(fixture.Target, InterfacePayload.EnsureAvailable(fixture.Directory, null, null, new()));
    }

    [Fact]
    public void ManifestCanInstallMultipleRelativeFiles()
    {
        using var fixture = new PayloadFixture();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("data")));
        using var manifest = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new PayloadManifest(1,
            [new("MuseRAM.UI.exe", 4, hash), new("resources/ui.dat", 4, hash)])));
        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("MuseRAM.UI.exe").Open(), new UTF8Encoding(false))) writer.Write("data");
            using (var writer = new StreamWriter(archive.CreateEntry("resources/ui.dat").Open(), new UTF8Encoding(false))) writer.Write("data");
        }
        zip.Position = 0;
        try
        {
            InterfacePayload.EnsureAvailable(fixture.Directory, manifest, zip, new());
            Assert.Equal("data", File.ReadAllText(Path.Combine(fixture.Directory, "resources/ui.dat")));
        }
        finally
        {
            File.Delete(Path.Combine(fixture.Directory, "resources/ui.dat"));
            Directory.Delete(Path.Combine(fixture.Directory, "resources"));
        }
    }

    [Fact]
    public void RenamedInterfaceBamlKeepsResourcePathsAndResolvesItsOwnAssembly()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("MuseRAM.UI.g.resources")!;
        using var resources = new ResourceReader(stream);
        var entries = resources.Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => entry.Value);
        Assert.Contains("app.baml", entries.Keys);
        Assert.Contains("themes/controls.baml", entries.Keys);
        Assert.Contains("themes/tokens.baml", entries.Keys);
        Assert.Contains("iconresources.baml", entries.Keys);
        foreach (var name in new[] { "app.baml", "themes/controls.baml" })
        {
            using var bytes = new MemoryStream();
            ((Stream)entries[name]!).CopyTo(bytes);
            var text = Encoding.UTF8.GetString(bytes.ToArray());
            Assert.Contains("/MuseRAM.UI;component/", text);
            Assert.DoesNotContain("/MuseRAM;component/", text);
        }
    }

    [Fact]
    public void BothExecutablesUseSharedBuildMetadataAndSimulatedBuildsDiffer()
    {
        Assert.Equal(BuildIdentity.Current, EngineMessage.DefaultBuildId);
        Assert.Equal(BuildIdentity.Current, typeof(MainWindow).GetProperty("CurrentBuildId",
            BindingFlags.NonPublic | BindingFlags.Static) is { } property ? property.GetValue(null)
            : typeof(MainWindow).GetField("CurrentBuildId", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null));
        Assert.Equal(BuildIdentity.Current, BuildIdentity.Read(typeof(UiTextCatalog).Assembly));
        string SimulateBuild()
        {
            var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.Run);
            assembly.SetCustomAttribute(new CustomAttributeBuilder(typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!,
                ["MuseRAM.BuildId", Guid.NewGuid().ToString("N")]));
            return BuildIdentity.Read(assembly);
        }
        Assert.NotEqual(SimulateBuild(), SimulateBuild());
        var references = typeof(EngineRoleHost).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        Assert.DoesNotContain("PresentationFramework", references);
        Assert.DoesNotContain("System.Windows.Forms", references);
        Assert.DoesNotContain("Microsoft.CSharp", references);
        Assert.DoesNotContain("System.Linq.Expressions", references);
    }

    [Fact]
    public void OldUpdaterArgumentsCompleteThroughNewEntryWithoutRealReplacement()
    {
        using var fixture = new PayloadFixture();
        var target = Path.Combine(fixture.Directory, "MuseRAM.exe");
        var updates = Path.Combine(fixture.Directory, "updates");
        System.IO.Directory.CreateDirectory(updates);
        var staged = Path.Combine(updates, "MuseRAM-next.exe");
        File.WriteAllText(target, "old"); File.WriteAllText(staged, "new");
        try
        {
            var args = UpdateLauncher.CreateReplacementStartInfo(staged, target, updates, 123).ArgumentList.ToArray();
            var operations = new FakeCompletionOperations();
            Assert.Equal(0, EngineProgram.Run(args, _ => throw new Exception("engine"), async arguments =>
            {
                Assert.True(UpdateCompletionService.TryParseArguments(arguments, staged, out var request));
                await UpdateCompletionService.CompleteAsync(request!, restart =>
                {
                    Assert.Equal(target, restart); operations.Steps.Add("restart");
                }, operations);
                return true;
            }, _ => throw new Exception("log"), _ => throw new Exception("dialog")));
            Assert.Equal(new[] { "wait:123", "copy", "replace", "restart" }, operations.Steps);
            Assert.Equal("old", File.ReadAllText(target));
        }
        finally { File.Delete(staged); File.Delete(target); System.IO.Directory.Delete(updates); }
    }

    [Theory]
    [InlineData("MuseRAM.UI.exe")]
    [InlineData("MuseRAM.UI.exe.old")]
    public void InterfaceAndRenamedInterfaceRemainProtected(string name) =>
        Assert.True(MuseRamProcessIdentity.IsOwnProcess(2, @"F:\isolated\" + name, 1, @"F:\isolated\MuseRAM.exe"));

    [Fact]
    public void TaskbarPropertiesUseEngineEntryAndNativePropertyLayout()
    {
        var store = new FakePropertyStore();
        TaskbarIdentity.Apply(store, @"F:\Muse RAM\MuseRAM.exe");
        Assert.Equal("MuseRAM", store.Values[5]);
        Assert.Equal("\"F:\\Muse RAM\\MuseRAM.exe\"", store.Values[2]);
        Assert.Equal("MuseRAM", store.Values[4]);
        Assert.Equal(@"F:\Muse RAM\MuseRAM.exe,0", store.Values[3]);
        Assert.True(store.Committed);
        Assert.Equal(20, Marshal.SizeOf<WindowPropertyKey>());
        Assert.Equal(24, Marshal.SizeOf<WindowPropertyValue>());
        Assert.Equal(8, Marshal.OffsetOf<WindowPropertyValue>("Pointer").ToInt32());
    }

    private sealed class FakePropertyStore : IWindowPropertyStore
    {
        internal readonly Dictionary<uint, string> Values = [];
        internal bool Committed;
        public int GetCount(out uint count) { count = 0; return 0; }
        public int GetAt(uint index, out WindowPropertyKey key) { key = default; return 0; }
        public int GetValue(in WindowPropertyKey key, out WindowPropertyValue value) { value = default; return 0; }
        public int SetValue(in WindowPropertyKey key, in WindowPropertyValue value)
        {
            Assert.Equal(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), key.Format);
            Assert.Equal(31, value.Type);
            Values.Add(key.Id, Marshal.PtrToStringUni(value.Pointer)!);
            return 0;
        }
        public int Commit() { Committed = true; return 0; }
    }

    private sealed class FakeCompletionOperations : UpdateCompletionOperations
    {
        internal readonly List<string> Steps = [];
        internal override Task WaitForExitAsync(int pid, TimeSpan timeout) { Steps.Add("wait:" + pid); return Task.CompletedTask; }
        internal override void Copy(string source, string target) => Steps.Add("copy");
        internal override void Replace(string source, string target, string? backup) => Steps.Add("replace");
        internal override bool Exists(string path) => false;
        internal override void Log(UpdateCompletionRequest request, string message) { }
    }

    private sealed class ReadOnlyOperations : PayloadOperations
    {
        internal override Stream Create(string path) => throw new UnauthorizedAccessException("read only");
    }

    private sealed class PayloadFixture : IDisposable
    {
        internal string Directory { get; } = Path.Combine(AppContext.BaseDirectory, "payload-test-" + Guid.NewGuid().ToString("N"));
        internal string Target => Path.Combine(Directory, "MuseRAM.UI.exe");
        internal string Manifest { get; set; } = JsonSerializer.Serialize(new PayloadManifest(1,
            [new("MuseRAM.UI.exe", 4, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("data"))))]));
        internal PayloadFixture() => System.IO.Directory.CreateDirectory(Directory);
        internal string Extract(PayloadOperations? operations = null, bool trailingSeparator = false)
        {
            using var manifest = new MemoryStream(Encoding.UTF8.GetBytes(Manifest));
            using var zip = new MemoryStream();
            using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(archive.CreateEntry("MuseRAM.UI.exe").Open(), new UTF8Encoding(false))) writer.Write("data");
            zip.Position = 0;
            return InterfacePayload.EnsureAvailable(Directory + (trailingSeparator ? Path.DirectorySeparatorChar : ""), manifest, zip, operations ?? new());
        }
        public void Dispose()
        {
            File.Delete(Target);
            File.Delete(Target + ".old");
            System.IO.Directory.Delete(Directory);
        }
    }
}
