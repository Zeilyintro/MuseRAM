namespace MuseRAM.App.Tests;

public sealed class TrayIconHostSourceTests
{
    [Fact]
    public void TrayIconHostDoesNotReferenceWpfOrDispatcher()
    {
        var code = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "TrayIconHost.cs"));

        Assert.DoesNotMatch(@"System\.Windows\.(?!Forms\b)", code);
        Assert.DoesNotContain("Dispatcher", code);
    }
}
