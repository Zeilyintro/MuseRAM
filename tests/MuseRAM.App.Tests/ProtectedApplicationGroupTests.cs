using MuseRAM.App;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

public sealed class ProtectedApplicationGroupTests
{
    [Fact]
    public void PartialProtectionShowsTotalAndProtectedWorkingSet()
    {
        var group = CreateGroup(
            ApplicationProtectionState.Partial,
            427L * 1024 * 1024,
            9L * 1024 * 1024);

        Assert.Equal("427 MB / 9 MB", group.Memory);
        Assert.Equal(9L * 1024 * 1024, group.ProtectedWorkingSetBytes);
    }

    [Fact]
    public void EntireFamilyProtectionShowsOnlyTotalWorkingSet()
    {
        var group = CreateGroup(
            ApplicationProtectionState.EntireFamily,
            427L * 1024 * 1024,
            427L * 1024 * 1024);

        Assert.Equal("427 MB", group.Memory);
    }

    [Fact]
    public void UpdateFromKeepsTheRowAndAnnouncesOnlyChangedSizes()
    {
        var group = CreateGroup(ApplicationProtectionState.Partial, 427L * 1024 * 1024, 9L * 1024 * 1024);
        group.IsExpanded = true;
        var executable = group.Executables[0];
        executable.IsExpanded = true;
        var groupChanges = new List<string?>();
        var executableChanges = new List<string?>();
        group.PropertyChanged += (_, e) => groupChanges.Add(e.PropertyName);
        executable.PropertyChanged += (_, e) => executableChanges.Add(e.PropertyName);

        group.UpdateFrom(CreateGroup(ApplicationProtectionState.Partial, 500L * 1024 * 1024, 12L * 1024 * 1024));

        Assert.Equal("500 MB / 12 MB", group.Memory);
        Assert.True(group.IsExpanded);
        Assert.True(executable.IsExpanded);
        Assert.Same(executable, group.Executables[0]);
        Assert.Contains(nameof(ProtectedApplicationGroup.Memory), groupChanges);
        Assert.Contains(nameof(ProtectedExecutableEntry.Memory), executableChanges);
        Assert.DoesNotContain(nameof(ProtectedExecutableEntry.Processes), executableChanges);

        groupChanges.Clear();
        group.UpdateFrom(CreateGroup(ApplicationProtectionState.Partial, 500L * 1024 * 1024, 12L * 1024 * 1024));
        Assert.Empty(groupChanges);
    }

    private static ProtectedApplicationGroup CreateGroup(
        ApplicationProtectionState protectionState,
        long totalWorkingSetBytes,
        long protectedWorkingSetBytes)
    {
        var executables = new[]
        {
            new ProtectedExecutableEntry(
                "family",
                "protected",
                @"C:\App\protected.exe",
                1,
                protectedWorkingSetBytes,
                Array.Empty<ProtectedProcessEntry>(),
                false)
        };
        return new ProtectedApplicationGroup(
            "key",
            "family",
            "App",
            @"C:\App\app.exe",
            protectionState,
            new[] { @"C:\App\app.exe" },
            executables,
            6,
            totalWorkingSetBytes,
            false,
            false,
            string.Empty,
            string.Empty,
            string.Empty,
            string.Empty);
    }
}
