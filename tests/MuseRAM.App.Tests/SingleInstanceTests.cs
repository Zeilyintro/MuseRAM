using MuseRAM.App;

namespace MuseRAM.App.Tests;

public sealed class SingleInstanceTests
{
    [Fact]
    public void UpdateCompletionRunsBeforeSingleInstanceGuard()
    {
        // MuseRAM.exe (engine) owns --apply-update and dispatches it before EngineRoleHost.Run,
        // which is where the instance mutex is taken; the old engine must not block the update.
        var engineRuns = 0;
        IReadOnlyList<string>? completed = null;
        var code = EngineProgram.Run(["--apply-update", "1", "target", "backup", "dir"],
            _ => { engineRuns++; return 0; }, arguments => { completed = arguments; return Task.FromResult(true); },
            _ => { }, _ => { });

        Assert.Equal(0, code);
        Assert.Equal(0, engineRuns);
        Assert.NotNull(completed);
    }

    [Fact]
    public void PrimaryInstanceFallbackChecksOnlyProcessesThatStartedEarlier()
    {
        // Two-process split: the engine role owns the instance mutex. The name-based "older process"
        // fallback is deliberately not used any more, because interface processes share the exe name
        // and an interface left behind by a crashed engine would block every restart. The helper's own
        // behaviour is still covered below.
        var role = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EngineRole", "EngineRoleHost.cs"));
        Assert.Contains("using var instance = new SingleInstanceGuard(ProcessInstanceNames.SingleInstanceMutexName);", role);
        Assert.DoesNotContain("SingleInstanceGuard.HasOtherProcess(", role);
        Assert.DoesNotContain("SingleInstanceGuard.HasOlderProcess(", role);
    }

    [Fact]
    public void OnlyFirstGuardWithSameNameIsPrimary()
    {
        var name = $@"Local\MuseRAM.Tests.{Guid.NewGuid():N}";
        using var first = new SingleInstanceGuard(name);
        using var second = new SingleInstanceGuard(name);

        Assert.True(first.IsPrimary);
        Assert.False(second.IsPrimary);
    }

    [Fact]
    public void SecondaryInstanceCanSignalThePrimaryInstance()
    {
        var name = $@"Local\MuseRAM.Tests.Activation.{Guid.NewGuid():N}";
        using var signaled = new ManualResetEventSlim();
        using var activation = new SingleInstanceActivation(name, signaled.Set);

        Assert.True(SingleInstanceActivation.TrySignal(name));
        Assert.True(signaled.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void DuplicateInstanceSignalsPrimaryBeforeFallingBackToADialog()
    {
        // A duplicate engine launch signals the running engine to open its window (unless it is a
        // background start) and exits; the engine role loads no WPF, so there is no dialog fallback.
        // A duplicate interface process exits quietly: only the engine starts interfaces.
        var role = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "EngineRole", "EngineRoleHost.cs"));
        var duplicate = role.IndexOf("if (!instance.IsPrimary)", StringComparison.Ordinal);
        var signal = role.IndexOf("SingleInstanceActivation.TrySignal(ProcessInstanceNames.ActivationName);", duplicate, StringComparison.Ordinal);
        var hidden = role.IndexOf("if (!StartupLaunchPolicy.ShouldStartHidden(args))", duplicate, StringComparison.Ordinal);
        Assert.True(duplicate >= 0);
        Assert.True(hidden > duplicate && signal > hidden);
        Assert.DoesNotContain("StartupThemedDialog", role);
        var app = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "App.xaml.cs"));
        Assert.Contains("_singleInstance = new SingleInstanceGuard(ProcessInstanceNames.InterfaceMutexName);", app);
        Assert.Contains("if (!_singleInstance.IsPrimary) { Shutdown(); return; }", app);
    }

    [Theory]
    [InlineData(UiLanguage.ChineseSimplified)]
    [InlineData(UiLanguage.English)]
    public void AlreadyRunningMessageExistsInEveryLanguage(UiLanguage language)
    {
        var text = UiTextCatalog.For(language);

        Assert.False(string.IsNullOrWhiteSpace(text["AlreadyRunningTitle"]));
        Assert.Contains("MuseRAM", text["AlreadyRunningMessage"]);
    }

    [Fact]
    public void ProcessFallbackIgnoresConcurrentNewerInstancesAndDetectsOlderOnes()
    {
        var currentStartedAt = new DateTime(2026, 7, 28, 10, 0, 0, DateTimeKind.Utc);

        Assert.False(SingleInstanceGuard.IsOlderProcessCandidate(
            candidateProcessId: 20,
            candidateStartedAtUtc: currentStartedAt.AddMilliseconds(1),
            currentProcessId: 10,
            currentProcessStartedAtUtc: currentStartedAt));
        Assert.True(SingleInstanceGuard.IsOlderProcessCandidate(
            candidateProcessId: 20,
            candidateStartedAtUtc: currentStartedAt.AddSeconds(-1),
            currentProcessId: 10,
            currentProcessStartedAtUtc: currentStartedAt));
        Assert.False(SingleInstanceGuard.IsOlderProcessCandidate(
            candidateProcessId: 10,
            candidateStartedAtUtc: currentStartedAt.AddSeconds(-1),
            currentProcessId: 10,
            currentProcessStartedAtUtc: currentStartedAt));
    }
}
