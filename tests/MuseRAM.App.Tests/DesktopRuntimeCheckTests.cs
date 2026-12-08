namespace MuseRAM.App.Tests;

[Collection("DesktopRuntimeCheck")]
public sealed class DesktopRuntimeCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "museram-runtime-" + Guid.NewGuid().ToString("N"));

    public DesktopRuntimeCheckTests() => DesktopRuntimeCheck.ResetForTests();

    [Theory]
    [InlineData("10.0.15", true)]
    [InlineData("10.2.1", true)]
    [InlineData("8.0.15", false)]
    [InlineData("11.0.0", false)]
    [InlineData("100.0.0", false)]
    [InlineData("preview", false)]
    public void OnlyAMajorTenDesktopRuntimeCounts(string version, bool expected)
    {
        Directory.CreateDirectory(Path.Combine(_root, "shared", "Microsoft.WindowsDesktop.App", version));
        Assert.Equal(expected, DesktopRuntimeCheck.HasDesktopRuntime([Path.Combine(_root, "missing"), _root]));
    }

    [Fact]
    public void BaseRuntimeAloneIsNotEnough()
    {
        Directory.CreateDirectory(Path.Combine(_root, "shared", "Microsoft.NETCore.App", "10.0.15"));
        Assert.False(DesktopRuntimeCheck.HasDesktopRuntime([_root]));
    }

    [Theory]
    [InlineData(6, false)] // download page
    [InlineData(7, true)]  // try anyway
    [InlineData(2, false)] // cancel
    public void MissingRuntimeAsksAndFollowsTheAnswer(int answer, bool starts)
    {
        var asked = 0;
        Assert.Equal(starts, DesktopRuntimeCheck.EnsureForInterface(
            Path.Combine(_root, "MuseRAM.UI.exe"), () => false, () => { asked++; return answer == 6 ? 2 : answer; }));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void FoundRuntimeIsRememberedAndSelfContainedInterfaceSkipsTheCheck()
    {
        var lookups = 0;
        Assert.True(DesktopRuntimeCheck.EnsureForInterface("x", () => { lookups++; return true; }, () => throw new InvalidOperationException()));
        Assert.True(DesktopRuntimeCheck.EnsureForInterface("x", () => { lookups++; return false; }, () => throw new InvalidOperationException()));
        Assert.Equal(1, lookups);

        DesktopRuntimeCheck.ResetForTests();
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, "hostfxr.dll"), []);
        Assert.True(DesktopRuntimeCheck.EnsureForInterface(Path.Combine(_root, "MuseRAM.UI.exe"),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException()));
    }

    public void Dispose()
    {
        DesktopRuntimeCheck.ResetForTests();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
