using System.Collections.Concurrent;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class EngineStateCommandTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private static (EngineHost Host, string Directory) Host(bool seed = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-b4b-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        if (seed) new BenefitLearningStore(Path.Combine(directory, "benefit-learning.json")).Save([
            new("one", .5, 2, 0, Now) { ComponentKey = "one|component:main", ValidSampleCount = 2, LateWorkingSetSamplesBytes = [100, 200] },
            new("one", .5, 1, 0, Now) { ComponentKey = "one|component:helper", ValidSampleCount = 1 },
            new("legacy", .5, 2, 0, Now)
        ], ["dismissed"], [new("one", [100, 200], Now, "launch") { ComponentKeys = ["one|component:main"], ModelVersion = StableStateSuppressionPolicy.NaturalStableStateModelVersion }]);
        var host = new EngineHost("test", directory, () => []);
        host.Settings.DiagnosticDataCollectionEnabled = true;
        return (host, directory);
    }

    [Theory]
    [InlineData(LearningAction.ClearAll, 0)]
    [InlineData(LearningAction.RemoveLegacy, 2)]
    [InlineData(LearningAction.RemoveFamilies, 1)]
    public void LearningClearMatchesOriginalMemoryAndStorage(LearningAction action, int remaining)
    {
        var (host, directory) = Host();
        var result = host.ChangeLearning(new(action, action == LearningAction.RemoveFamilies ? ["one"] : null));
        Assert.Equal(StateResultCode.Success, result.Code);
        Assert.Equal(remaining, host.GetLearning(Now).Records.Length);
        var stored = new BenefitLearningStore(Path.Combine(directory, "benefit-learning.json")).LoadWithStatus();
        Assert.Equal(remaining, stored.Records.Count);
        Assert.Equal(host.GetLearning(Now).DismissedSuggestionIds, stored.DismissedSuggestionIds);
        Assert.Equal(action == LearningAction.RemoveFamilies ? 1 : 0, result.FamiliesRemoved);
    }

    [Fact]
    public void ResetStableScopePreservesBenefitRecordsAndSettings()
    {
        var (host, directory) = Host();
        var key = ApplicationStableScopeIdentity.For(host.GetLearning(Now).FamilyStableRecords.Single());
        var result = host.ChangeLearning(new(LearningAction.ResetStableAnchor, [key]));
        Assert.Equal(StateResultCode.Success, result.Code);
        Assert.Empty(host.GetLearning(Now).FamilyStableRecords);
        Assert.Equal(3, host.GetLearning(Now).Records.Length);
        Assert.Empty(host.Settings.StableAnchorSettings);
        Assert.Empty(new BenefitLearningStore(Path.Combine(directory, "benefit-learning.json")).LoadWithStatus().FamilyStableRecords);
    }

    [Fact]
    public void DismissIsCaseInsensitivePersistentAndNoChangeDoesNotNotify()
    {
        var (host, directory) = Host();
        var events = 0;
        host.StateEvent += create => { Assert.Equal(EngineEventKind.BenefitLearningChanged, create().Code); events++; };
        Assert.Equal(StateResultCode.Success, host.ChangeLearning(new(LearningAction.DismissSuggestions, ["NEW", "new"])).Code);
        Assert.Equal(2, host.GetLearning(Now).DismissedSuggestionIds.Length);
        Assert.Contains("new", new BenefitLearningStore(Path.Combine(directory, "benefit-learning.json")).LoadWithStatus().DismissedSuggestionIds);
        Assert.Equal(StateResultCode.NoChange, host.ChangeLearning(new(LearningAction.RemoveFamilies, ["missing"])).Code);
        Assert.Equal(StateResultCode.NoChange, host.ChangeLearning(new(LearningAction.ResetStableAnchor, ["missing"])).Code);
        Assert.Equal(1, events);
    }

    [Theory]
    [InlineData(LearningAction.RemoveFamilies)]
    [InlineData(LearningAction.ResetStableAnchor)]
    [InlineData(LearningAction.DismissSuggestions)]
    [InlineData((LearningAction)999)]
    public void InvalidLearningDoesNotMutateOrSave(LearningAction action)
    {
        var (host, directory) = Host();
        var before = File.ReadAllText(Path.Combine(directory, "benefit-learning.json"));
        Assert.Equal(StateResultCode.InvalidRequest, host.ChangeLearning(new(action)).Code);
        Assert.Equal(before, File.ReadAllText(Path.Combine(directory, "benefit-learning.json")));
        Assert.Equal(3, host.GetLearning(Now).Records.Length);
    }

    [Fact]
    public void LearningSaveFailureRetainsOriginalBestEffortSemanticsAndExactLog()
    {
        var (host, directory) = Host(false);
        Directory.CreateDirectory(Path.Combine(directory, "benefit-learning.json"));
        var result = host.ChangeLearning(new(LearningAction.DismissSuggestions, ["new"]));
        Assert.Equal(StateResultCode.Success, result.Code);
        Assert.Contains("new", host.GetLearning(Now).DismissedSuggestionIds);
        Assert.Contains("[WARN] Unable to save benefit-learning data.", File.ReadAllText(host.DiagnosticLog.LogFile));
    }

    [Fact]
    public void DiagnosticClearRejectsReentryAndResetsQueueGenerationAndState()
    {
        var (host, directory) = Host(false);
        host.CalibrationWriteGeneration = 7;
        host.DiagnosticClearInProgress = 1;
        File.WriteAllText(Path.Combine(directory, "calibration.jsonl"), "keep");
        Assert.Equal(StateResultCode.InProgress, host.ClearDiagnosticData().Code);
        Assert.Equal(7, host.CalibrationWriteGeneration);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(directory, "calibration.jsonl")));
        host.DiagnosticClearInProgress = 0;
        host.LastCandidateCalibrations[OptimizationTriggerKind.Manual] = (Now, "old");
        host.LastLargeMemoryOpportunityAt = Now;
        host.DiagnosticLog.Info("old");
        File.WriteAllText(host.DiagnosticLog.LogFile + ".previous", "previous");
        Assert.Equal(StateResultCode.Success, host.ClearDiagnosticData().Code);
        Assert.Equal(8, host.CalibrationWriteGeneration);
        Assert.Equal(0, host.DiagnosticClearInProgress);
        Assert.Empty(host.LastCandidateCalibrations);
        Assert.Null(host.LastLargeMemoryOpportunityAt);
        Assert.Empty(host.ActivityThresholdShadowStates);
        Assert.False(File.Exists(Path.Combine(directory, "calibration.jsonl")));
        Assert.False(File.Exists(host.DiagnosticLog.LogFile));
        Assert.False(File.Exists(host.DiagnosticLog.LogFile + ".previous"));
    }

    [Fact]
    public void DiagnosticDeleteFailureKeepsLaterResetsAndReleasesFlag()
    {
        var (host, directory) = Host(false);
        var path = Path.Combine(directory, "calibration.jsonl");
        File.WriteAllText(path, "held");
        host.LastCandidateCalibrations[OptimizationTriggerKind.Manual] = (Now, "keep");
        using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = host.ClearDiagnosticData();
        Assert.Equal(StateResultCode.Failed, result.Code);
        Assert.NotNull(result.Error);
        Assert.Equal(1, host.CalibrationWriteGeneration);
        Assert.Equal(0, host.DiagnosticClearInProgress);
        Assert.Single(host.LastCandidateCalibrations);
        Assert.Contains("[WARN] Unable to clear diagnostic data.", File.ReadAllText(host.DiagnosticLog.LogFile));
    }

    [Fact]
    public async Task CalibrationQueueDropsOldGenerationAndClearKeepsDeleteOrder()
    {
        var (host, directory) = Host(false);
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        host.QueueCalibrationWrite(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(5)); });
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        var staleRan = false;
        host.QueueCalibrationWrite(() => staleRan = true);
        var generation = host.CalibrationWriteGeneration;
        host.CalibrationWriteGeneration++;
        release.Set();
        await host.CalibrationWriteQueue;
        Assert.False(staleRan);
        host.CalibrationWriteGeneration = generation;
        // Locking the later diagnostic file proves calibration deletion happens first.
        File.WriteAllText(Path.Combine(directory, "calibration.jsonl"), "calibration");
        host.DiagnosticLog.Info("held");
        using var held = File.Open(host.DiagnosticLog.LogFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(StateResultCode.Failed, host.ClearDiagnosticData().Code);
        Assert.False(File.Exists(Path.Combine(directory, "calibration.jsonl")));
        Assert.Equal(0, host.DiagnosticClearInProgress);
    }

    [Fact]
    public void ClearHealthResetsLiveAndStoredHours()
    {
        var (host, directory) = Host(false);
        var memory = new MemorySnapshot(1024 * 1024, 512 * 1024, 50);
        var hour = new HealthHour(Now, new(60, 50, 50, 0, 0, 20, 20, 1024 * 1024), []);
        new HealthDataStore(Path.Combine(directory, "health")).Append(hour);
        host.HealthAccumulator.Observe(Now, memory, []);
        Assert.Equal(StateResultCode.Success, host.ClearHealthData().Code);
        Assert.Null(host.HealthAccumulator.Snapshot());
        Assert.Empty(host.LoadHealthHours(Now, null));
    }

    [Fact]
    public void HistoryAppendsNewestAndCapsAtThirtyAndLogsOriginalText()
    {
        var (host, directory) = Host(false);
        for (var i = 0; i < 32; i++) host.AddActivityHistory(ActivityHistoryEntry.Create("HistoryProfileFormat", [i]), "original " + i);
        var stored = new ActivityHistoryStore(Path.Combine(directory, "history.json")).Load();
        Assert.Equal(30, stored.Count);
        Assert.Equal("31", stored[0].Arguments.Single());
        Assert.Equal("2", stored[^1].Arguments.Single());
        Assert.Contains("[INFO] original 31", File.ReadAllText(host.DiagnosticLog.LogFile));
    }

    [Fact]
    public async Task UiCalibrationWritesOnlyValidEnabledSamples()
    {
        var (host, directory) = Host(false);
        Assert.Equal(StateResultCode.InvalidRequest, host.RecordUiCalibration(new()).Code);
        Assert.Equal(StateResultCode.Success, host.RecordUiCalibration(new(Stall: new(Now, "test", "ui", 100, false, null))).Code);
        await host.CalibrationWriteQueue;
        Assert.Contains("ui", File.ReadAllText(Path.Combine(directory, "calibration.jsonl")));
        host.Settings.DiagnosticDataCollectionEnabled = false;
        Assert.Equal(StateResultCode.Success, host.RecordUiCalibration(new(Stall: new(Now, "test", "disabled", 100, false, null))).Code);
        await host.CalibrationWriteQueue;
        Assert.DoesNotContain("disabled", File.ReadAllText(Path.Combine(directory, "calibration.jsonl")));
    }

    [Fact]
    public Task RealChannelQueriesAreIndependentCopiesAndEventsAreLazy() => OnOwner(async context =>
    {
        var (host, directory) = Host();
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        host.NotifyStateEvent(EngineEventKind.RuleStatesChanged);
        Assert.Equal(0, server.EventsBuilt);
        using var client = new EngineClient(channel, context);
        var events = new List<EngineEventKind>();
        client.EventReceived += notification => events.Add(notification.Code);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        var learning = (await client.GetLearningAsync()).Learning!;
        ((IList<long>)learning.Records[0].LateWorkingSetSamplesBytes)[0] = -1;
        learning.DismissedSuggestionIds[0] = "client";
        Assert.Equal(100, host.GetLearning(Now).Records[0].LateWorkingSetSamplesBytes[0]);
        Assert.DoesNotContain("client", host.GetLearning(Now).DismissedSuggestionIds);
        await client.ChangeLearningAsync(new(LearningAction.DismissSuggestions, ["new"]));
        Assert.Contains(EngineEventKind.BenefitLearningChanged, events);
        var added = await client.AddActivityHistoryAsync(ActivityHistoryEntry.Create("test", ["arg"]), "original");
        ((IList<string>)added.History![0].Arguments)[0] = "client";
        Assert.Equal("arg", host.ActivityHistory[0].Arguments[0]);
        var rebound = new ReboundHistoryRun(1, OptimizationRunKind.Manual, Now, Now, ReboundObservationState.Completed, [new("app", 10, 1)]);
        host.ReboundRunHistory.Add(rebound);
        var queried = (await client.GetReboundDataAsync(Now)).Rebound!;
        queried.Runs[0] = queried.Runs[0] with { Sequence = 999 };
        Assert.Equal(1, host.ReboundRunHistory[0].Sequence);
        host.Settings.ApplicationOptimizationRules = [new() { Id = "rule", Enabled = false, Targets = [new() { Path = @"C:\app.exe" }] }];
        var rules = (await client.GetRuleStatesAsync()).Rules!;
        Assert.Equal("ApplicationRuleDisabled", rules.Single().NextCheckKey);
        rules[0] = new() { Id = "client" };
        Assert.Equal("rule", host.GetRuleStates(Now).Single().Id);
        new HealthDataStore(Path.Combine(directory, "health")).Append(new(Now, new(60, 50, 50, 0, 0, 20, 20, 1000), []));
        var hours = (await client.GetHealthHoursAsync(Now)).HealthHours!;
        hours[0] = hours[0] with { Start = DateTimeOffset.MinValue };
        Assert.NotEqual(DateTimeOffset.MinValue, (await client.GetHealthHoursAsync(Now)).HealthHours![0].Start);
        Assert.False((await client.ObserveReboundRateAsync(default, Now)).Rate!.HasResult);
        await runtime.RefreshSnapshotAsync(true);
        await client.GetCoreSnapshotAsync();
        Assert.Contains(EngineEventKind.RuleStatesChanged, events);
        Assert.Contains(EngineEventKind.ReboundHistoryChanged, events);
        var built = server.EventsBuilt;
        channel.Dispose();
        host.NotifyStateEvent(EngineEventKind.BenefitLearningChanged);
        Assert.Equal(built, server.EventsBuilt);
    });

    [Fact]
    public Task RuntimeCommandsAndUiLogRunOnOwnerAndKeepExceptionText() => OnOwner(async context =>
    {
        var (host, _) = Host(false);
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        Assert.Equal(StateResultCode.Success, (await client.SetHealthWindowVisibleAsync(true)).StateResult!.Code);
        Assert.True(host.HealthWindowVisible);
        client.DiagnosticLog.Warning("original message", new IOException("disk\nfull"));
        await client.GetCoreSnapshotAsync();
        Assert.Contains("[WARN] original message | IOException: disk full", File.ReadAllText(host.DiagnosticLog.LogFile));
        var threads = new List<int>();
        host.StateEvent += create => { _ = create(); threads.Add(Environment.CurrentManagedThreadId); };
        Assert.Equal(StateResultCode.Success, (await client.RefreshObservationAsync(true)).StateResult!.Code);
        Assert.All(threads, id => Assert.Equal(context.Owner, id));
        Assert.Equal(StateResultCode.Success, (await client.SampleMemoryAsync()).StateResult!.Code);
        Assert.Equal(StateResultCode.Success, (await client.ForegroundProcessChangedAsync(int.MaxValue)).StateResult!.Code);
        Assert.Equal(StateResultCode.Success, (await client.SessionEndingAsync()).StateResult!.Code);
        Assert.Equal(StateResultCode.Success, (await client.ClearHealthDataAsync()).StateResult!.Code);
        Assert.Equal(StateResultCode.Success, (await client.ClearDiagnosticDataAsync()).StateResult!.Code);
        Assert.Equal(StateResultCode.Success, (await client.RecordUiCalibrationAsync(new(Stall: new(Now, "test", "codec", 100, false, null)))).StateResult!.Code);
        await host.CalibrationWriteQueue;
        Assert.Contains("codec", File.ReadAllText(Path.Combine(Path.GetDirectoryName(host.DiagnosticLog.LogFile)!, "calibration.jsonl")));
    });

    [Fact]
    public Task HealthEventsFollowStoredHourAndUseOwnerThread() => OnOwner(async context =>
    {
        var (host, _) = Host(false);
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampled = false;
        client.EventReceived += notification =>
        {
            if (notification.Code == EngineEventKind.HealthSampled)
            {
                Assert.Equal(context.Owner, Environment.CurrentManagedThreadId);
                Assert.NotNull(notification.HealthSample);
                sampled = true;
            }
            if (notification.Code == EngineEventKind.HealthStored)
            {
                Assert.Equal(context.Owner, Environment.CurrentManagedThreadId);
                Assert.NotEmpty(host.LoadHealthHours(Now, null));
                stored.TrySetResult();
            }
        };
        client.Connect();
        await client.GetCoreSnapshotAsync();
        host.CurrentMemory = new(1024 * 1024, 512 * 1024, 50);
        host.HealthAccumulator.Observe(Now.AddHours(-1), host.CurrentMemory, []);
        host.ObserveHealth();
        await stored.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sampled);
    });

    [Fact]
    public void WeeklyHealthQueryUsesRealCompressedCodecWithoutLosingAppFields()
    {
        var apps = Enumerable.Range(0, 200).Select(i => new HealthAppHour("app" + i, "name" + i,
            60, 1000, 2000, 1500, 2500, 0, 60, 0, 0, 1, 1, 1, 2, 3, 4, 3)
            { AveragePrivateWorkingSetBytes = 1234 }).ToArray();
        var hours = Enumerable.Range(0, 168).Select(i => new HealthHour(Now.AddHours(-i),
            new(60, 50, 60, 0, 0, 10, 20, 100000), apps)).ToArray();
        var frame = EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Response, RequestId = 1,
            Response = new(EngineResponseStatus.Success, HealthHours: hours) });
        Assert.True(frame.Length < EngineMessageCodec.MaximumPayloadBytes);
        var decoded = EngineMessageCodec.Decode(frame, out var consumed);
        Assert.Equal(EngineDecodeStatus.Success, decoded.Status);
        Assert.Equal(frame.Length, consumed);
        Assert.Equal(168, decoded.Message!.Response!.HealthHours!.Length);
        Assert.Equal(1234, decoded.Message.Response.HealthHours[0].Apps[199].AveragePrivateWorkingSetBytes);
    }

    [Fact]
    public void DiagnosticClearActuallyResetsEachTrackerAndPreviewState()
    {
        var (host, _) = Host(false);
        var trackers = new object[] { host.ProcessIoCalibrationTracker, host.ProcessCpuCalibrationTracker, host.ActivityThresholdShadowTracker };
        foreach (var tracker in trackers)
        {
            var field = tracker.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Single(field => typeof(System.Collections.IDictionary).IsAssignableFrom(field.FieldType));
            var dictionary = (System.Collections.IDictionary)field.GetValue(tracker)!;
            var types = field.FieldType.GetGenericArguments();
            var key = types[0] == typeof(string) ? "old" : System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(types[0]);
            dictionary.Add(key, System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(types[1]));
        }
        var preview = typeof(EngineHost).GetField("_lastPreviewCandidateFamilyKeys", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        preview.SetValue(host, new HashSet<string> { "old" });
        Assert.Equal(StateResultCode.Success, host.ClearDiagnosticData().Code);
        foreach (var tracker in trackers)
        {
            var dictionary = (System.Collections.IDictionary)tracker.GetType().GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .Single(field => typeof(System.Collections.IDictionary).IsAssignableFrom(field.FieldType)).GetValue(tracker)!;
            Assert.Empty(dictionary);
        }
        Assert.Null(preview.GetValue(host));
    }

    [Fact]
    public Task BackgroundUiLoggingPostsToClientContextAndShutdownDrainsWrites() => OnOwner(async context =>
    {
        var (host, _) = Host(false);
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        await Task.Run(() => client.DiagnosticLog.Warning("worker log", new IOException("worker error")));
        var first = client.ChangeLearningAsync(new(LearningAction.DismissSuggestions, ["first"]));
        var second = client.ChangeLearningAsync(new(LearningAction.ClearAll));
        await client.DrainStateRequestsAsync();
        Assert.Equal(StateResultCode.Success, (await first).StateResult!.Code);
        Assert.Equal(StateResultCode.Success, (await second).StateResult!.Code);
        Assert.Empty(host.GetLearning(Now).DismissedSuggestionIds);
        Assert.Contains("[WARN] worker log | IOException: worker error", File.ReadAllText(host.DiagnosticLog.LogFile));
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewEnumFieldsAreValidatedByRealCodec(bool request)
    {
        var frame = EngineMessageCodec.Encode(request
            ? new() { Kind = EngineMessageKind.Request, RequestId = 1, Request = new(EngineRequestKind.ChangeLearning, Learning: new((LearningAction)999)) }
            : new() { Kind = EngineMessageKind.Response, RequestId = 1, Response = new(EngineResponseStatus.Success, StateResult: new((StateResultCode)999)) });
        Assert.Equal(EngineDecodeStatus.InvalidMessage, EngineMessageCodec.Decode(frame, out _).Status);
    }

    [Fact]
    public Task OverlappingDiagnosticClearsAreRejectedAcrossActualChannel() => OnOwner(async context =>
    {
        var (host, _) = Host(false);
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        host.QueueCalibrationWrite(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(5)); });
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        var first = client.ClearDiagnosticDataAsync();
        var second = client.ClearDiagnosticDataAsync();
        try
        {
            var rejected = await second;
            Assert.Equal(StateResultCode.InProgress, rejected.StateResult!.Code);
            Assert.Equal(1, host.DiagnosticClearInProgress);
            Assert.Equal(1, host.CalibrationWriteGeneration);
            var drain = client.DrainStateRequestsAsync();
            await client.GetCoreSnapshotAsync();
            Assert.False(drain.IsCompleted);
            release.Set();
            await drain;
        }
        finally { release.Set(); }
        Assert.Equal(StateResultCode.Success, (await first).StateResult!.Code);
        Assert.Equal(0, host.DiagnosticClearInProgress);
    });

    private static Task OnOwner(Func<Pump, Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var pump = new Pump();
            SynchronizationContext.SetSynchronizationContext(pump);
            pump.Post(async _ =>
            {
                try { await action(pump); done.SetResult(); }
                catch (Exception exception) { done.SetException(exception); }
                finally { pump.Finish(); }
            }, null);
            pump.Run();
        }) { IsBackground = true };
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
    private sealed class Pump : SynchronizationContext, IDisposable
    {
        public int Owner { get; } = Environment.CurrentManagedThreadId;
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));
        public void Run() { foreach (var work in _queue.GetConsumingEnumerable()) work.Callback(work.State); }
        public void Finish() => _queue.CompleteAdding();
        public void Dispose() => _queue.Dispose();
    }
    private sealed class Hooks : IEngineObservationHooks
    {
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) { }
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException();
        public TimeSpan CurrentSessionUptime() => TimeSpan.Zero;
    }
}
