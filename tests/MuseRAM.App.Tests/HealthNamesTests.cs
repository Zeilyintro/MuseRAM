using MuseRAM.App;

namespace MuseRAM.App.Tests;

public sealed class HealthNamesTests
{
    private const string Desktop = "package:claude_pzs8sxrjxfjjc";
    private const string Code = @"directory:c:\users\me\appdata\local\claude-data\claude_pzs8sxrjxfjjc\claude-code\2.1.325\806e0a45e6f5";

    [Fact]
    public void UniqueNamesStayAsTheyAre()
    {
        var names = HealthNames.Resolve(new[] { ("directory:c:\a", "msedge"), ("directory:c:\b", "WeChat") }, _ => "Product", "{0} · {1}");

        Assert.Equal("msedge", names["directory:c:\a"]);
        Assert.Equal("WeChat", names["directory:c:\b"]);
    }

    [Fact]
    public void SameNamedProgramsUseTheirProductNames()
    {
        var products = new Dictionary<string, string> { [Desktop] = "Claude", [Code] = "Claude Code" };

        var names = HealthNames.Resolve(new[] { (Desktop, "claude"), (Code, "claude"), (Desktop, "claude") }, key => products[key], "{0} · {1}");

        Assert.Equal("Claude", names[Desktop]);
        Assert.Equal("Claude Code", names[Code]);
    }

    [Fact]
    public void WithoutTellingProductNamesTheFolderIsAppended()
    {
        // Not running (no product name known): the differing folder tells them apart.
        var names = HealthNames.Resolve(new[] { (Desktop, "claude"), (Code, "claude") }, _ => null, "{0} · {1}");

        Assert.Equal(@"claude · claude_pzs8sxrjxfjjc", names[Desktop]);
        Assert.StartsWith("claude · ", names[Code]);
        Assert.NotEqual(names[Desktop], names[Code]);

        // Equal product names do not help either.
        var same = HealthNames.Resolve(new[] { (@"directory:c:\nodejs", "node"), (@"directory:c:\adobe\libs", "node") }, _ => "Node.js", "{0} · {1}");
        Assert.Equal("node · nodejs", same[@"directory:c:\nodejs"]);
        Assert.Equal(@"node · adobe\libs", same[@"directory:c:\adobe\libs"]);
    }
}
