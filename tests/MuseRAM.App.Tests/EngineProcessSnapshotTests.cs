using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

public sealed class EngineProcessSnapshotTests(ITestOutputHelper output)
{
    private static ProcessSnapshot Process(int id, string? path = null, bool optional = false) =>
        new(id, "应用🌱", path, optional ? null : id - 1, 128 * 1024 * 1024, .1, 12.5, false,
            false, true, 95, optional ? null : 133000000000000000L + id,
            optional ? null : "窗口é", true, optional ? null : DateTimeOffset.UnixEpoch)
        {
            PageFaultCount = 42, PrivateBytes = 17, HandleCount = 9, PrivateWorkingSetBytes = 81,
            IoReadBytesPerSecond = 1.25, IoWriteBytesPerSecond = 11.25, IoSampleIntervalSeconds = 3,
            IoReadTransferCount = ulong.MaxValue, IoWriteTransferCount = 19,
            IoReadDeltaBytes = 100, IoWriteDeltaBytes = 200
        };

    private static EngineMessage Message(EngineProcessSnapshot snapshot) => new()
        { Kind = EngineMessageKind.ProcessSnapshot, Revision = snapshot.Revision, ProcessSnapshot = snapshot };

    private static EngineProcessSnapshot Copy(EngineProcessSnapshot snapshot)
    {
        var frame = EngineMessageCodec.Encode(Message(snapshot));
        var decoded = EngineMessageCodec.Decode(frame, out var consumed);
        Assert.Equal(EngineDecodeStatus.Success, decoded.Status);
        Assert.Equal(frame.Length, consumed);
        Assert.Equal(frame, EngineMessageCodec.Encode(decoded.Message!));
        return decoded.Message!.ProcessSnapshot!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessAndPreviewRoundTripWithIndependentGraphs(bool empty)
    {
        var processes = new[] { Process(701, @"C:\中文\应用.exe"), Process(702, optional: true) };
        var families = empty ? Array.Empty<ProcessFamilySnapshot>() : new[] { new ProcessFamilySnapshot("é应用", "应用🌱", null, processes) };
        var plan = new OptimizationPlan(!empty, "预览", Array.Empty<OptimizationCandidate>(), OptimizationPlanOutcome.NoCandidates);
        if (!empty) plan = plan with
        {
            Candidates = new[] { new OptimizationCandidate(families[0], new[] { processes[1] }, 97.5, 123, "原因") },
            CandidateEvaluations = new[] { new CandidateEvaluation("é应用", "应用🌱", false, 2, 1,
                new[] { CandidateExclusionReason.ReleasePacing, CandidateExclusionReason.Frozen })
                { TargetProcessIds = new[] { 702 }, LegacyIdleScore = 98, TargetWorkingSetBytes = 123 } }
        };
        var original = new EngineProcessSnapshot
        {
            Revision = 7, ObservationRevision = 3, ObservedAt = DateTimeOffset.UnixEpoch,
            Families = families, Memory = new(100, 70, 30) { CommitLimitBytes = 200, AvailableCommitBytes = 80 },
            Preview = EnginePreviewSnapshot.FromPlan(plan), Evaluations = plan.CandidateEvaluations,
            Activity = new Dictionary<string, BackgroundActivity> { ["é应用"] = new("é应用", BackgroundActivityState.Idle, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(6), 4) },
            StrictActivity = new Dictionary<string, BackgroundActivity> { ["é应用"] = new("é应用", BackgroundActivityState.Working, TimeSpan.Zero, TimeSpan.Zero, 1) },
            CandidateIdleReadiness = new Dictionary<int, CandidateIdleReadiness> { [702] = new(702, 4, true) { LowActivitySince = DateTimeOffset.UnixEpoch } },
            ObservationStatuses = new[] { EngineStableObservationDisplay.FromStatus(new NaturalStableObservationStatus("scope", new[] { "component" },
                NaturalStableObservationOrigin.HistoricalBoundedConfirmation, DateTimeOffset.UnixEpoch,
                DateTimeOffset.MaxValue, false) { ValidationDeadline = DateTimeOffset.UnixEpoch.AddHours(1),
                ContinuousStableSince = DateTimeOffset.UnixEpoch, RequiresFirstBootAnchorGate = true }) },
            Display = new() { ["é应用"] = new() { Row = new() { Frozen = new(DateTimeOffset.UnixEpoch, 123),
                Backoff = new(null, true, true, true), LearningSampleCount = 3,
                ReviewSchedule = new(DateTimeOffset.UnixEpoch, 1, 2, 3, 4, true, true, 2) } } }
        };
        var copy = Copy(original);
        Assert.Equal(original.Memory, copy.Memory);
        Assert.Equal(original.ObservationRevision, copy.ObservationRevision);
        Assert.Equal(original.ObservedAt, copy.ObservedAt);
        Assert.Equal(original.Activity["é应用"], copy.Activity["é应用"]);
        Assert.Equal(original.StrictActivity["é应用"], copy.StrictActivity["é应用"]);
        Assert.Equal(original.CandidateIdleReadiness[702], copy.CandidateIdleReadiness[702]);
        Assert.Equal(original.Display["é应用"].Row, copy.Display["é应用"].Row with
            { ComponentKeys = original.Display["é应用"].Row.ComponentKeys, StableComponentKeys = original.Display["é应用"].Row.StableComponentKeys });
        Assert.NotSame(original.Display, copy.Display);
        Assert.Equal(original.ObservationStatuses[0].HasFiniteDeadline, copy.ObservationStatuses[0].HasFiniteDeadline);
        Assert.Equal(original.ObservationStatuses[0].ValidationDeadline, copy.ObservationStatuses[0].ValidationDeadline);
        Assert.Equal(original.ObservationStatuses[0].ComponentKeys, copy.ObservationStatuses[0].ComponentKeys);
        if (empty) { Assert.Empty(copy.Families); Assert.Empty(copy.Preview!.Candidates); return; }
        Assert.NotSame(families, copy.Families);
        Assert.NotSame(processes, copy.Families[0].Processes);
        Assert.NotSame(processes[0], copy.Families[0].Processes[0]);
        Assert.Equal(processes, copy.Families[0].Processes);
        var restored = copy.Preview!.ToPlan(copy.Families);
        Assert.Equal(new[] { 702 }, restored.Candidates[0].TargetProcesses.Select(p => p.ProcessId));
        Assert.Equal(plan.CandidateEvaluations[0].ExclusionReasons, restored.CandidateEvaluations[0].ExclusionReasons);
        Assert.Equal(plan.Candidates[0].PotentialReleaseBytes, restored.Candidates[0].PotentialReleaseBytes);
        ((IList<ProcessSnapshot>)copy.Families[0].Processes)[0] = processes[0] with { Name = "client" };
        Assert.Equal("应用🌱", original.Families[0].Processes[0].Name);
        var json = Encoding.UTF8.GetString(EngineMessageCodec.Encode(Message(original)));
        Assert.DoesNotContain("HasForegroundProcess", json);
        Assert.DoesNotContain("IdleConfidenceScore\":97.5,\"WorkingSetBytes", json);
    }

    [Fact]
    public void PreviewMatchesOriginalPlannerIncludingPauseReasonsAndOrder()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-preview-" + Guid.NewGuid().ToString("N"));
        var engine = new EngineHost("test", directory, () => []);
        var now = DateTimeOffset.Now;
        engine.Settings.IntelligentCandidateSelection = true;
        engine.CurrentMemory = new(16UL << 30, 4UL << 30, 75);
        engine.Families = Enumerable.Range(1, 8).Select(i => new ProcessFamilySnapshot("app" + i, "应用" + i, @"C:\apps",
            new[] { Process(10000 + i, @"C:\apps\app" + i + ".exe") with { IsForeground = i == 2, HasVisibleWindow = i == 3,
                WorkingSetBytes = i == 4 ? 10 : 256L << 20, HasReliableActivitySample = i != 5, ParentProcessId = null } })).ToArray();
        engine.CandidateIdleReadiness = engine.Families.SelectMany(f => f.Processes).ToDictionary(p => p.ProcessId,
            p => new CandidateIdleReadiness(p.ProcessId, 9, true) { LowActivitySince = now.AddHours(-1) });
        engine.Activity = engine.Families.ToDictionary(f => f.Key,
            f => new BackgroundActivity(f.Key, BackgroundActivityState.Idle, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), 100));
        var settings = engine.ResolvePreviewSettings();
        var protection = engine.CurrentProtectionRules();
        var original = OriginalPreviewPlan.Create(now, protection, settings, engine);
        var moved = engine.CreatePreviewPlan(now, protection, settings);
        Assert.Equal(EngineMessageCodec.Encode(Message(new() { Revision = 1, Preview = EnginePreviewSnapshot.FromPlan(original) })),
            EngineMessageCodec.Encode(Message(new() { Revision = 1, Preview = EnginePreviewSnapshot.FromPlan(moved) })));
        Assert.NotEmpty(moved.CandidateEvaluations);
        Assert.NotEmpty(moved.Candidates);
        Assert.Contains(moved.CandidateEvaluations, e => !e.IsEligible);
    }

    [Fact]
    public async Task SubscriptionOwnsAllProcessWorkAndDeliversOnOwnerContext() => await OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context, () => new[] { Process(10101, @"C:\apps\sample.exe") });
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            client.Connect();
            await client.GetCoreSnapshotAsync();
            var received = new List<EngineProcessSnapshot>();
            client.ProcessSnapshotReceived += snapshot =>
            {
                Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId);
                received.Add(snapshot);
            };
            await runtime.RefreshSnapshotAsync();
            Assert.Equal(0, server.ProcessSnapshotsBuilt);
            Assert.Equal(0, server.ProcessSnapshotsEncoded);
            Assert.Equal(0, engine.PreviewPlansBuilt);
            Assert.Equal(0, engine.CandidateTransitionsRecorded);
            await client.RefreshPreviewAsync();
            Assert.Equal(0, server.ProcessSnapshotsBuilt);
            await client.SetProcessSubscriptionAsync(new(true, true, true));
            var count = received.Count;
            await runtime.RefreshSnapshotAsync();
            await client.GetCoreSnapshotAsync();
            Assert.Equal(count + 1, received.Count);
            Assert.Equal(engine.ObservationRevision, received[^1].ObservationRevision);
            Assert.NotSame(engine.Families, received[^1].Families);
            Assert.NotSame(engine.Families[0], received[^1].Families[0]);
            Assert.Equal(engine.Families[0].Processes, received[^1].Families[0].Processes);
            await client.SetProcessSubscriptionAsync(new());
            var built = server.ProcessSnapshotsBuilt;
            var encoded = server.ProcessSnapshotsEncoded;
            var plans = engine.PreviewPlansBuilt;
            var records = engine.CandidateTransitionsRecorded;
            await runtime.RefreshSnapshotAsync();
            await client.RefreshPreviewAsync();
            Assert.Equal(built, server.ProcessSnapshotsBuilt);
            Assert.Equal(encoded, server.ProcessSnapshotsEncoded);
            Assert.Equal(plans, engine.PreviewPlansBuilt);
            Assert.Equal(records, engine.CandidateTransitionsRecorded);
            await client.SetProcessSubscriptionAsync(new(true));
            await runtime.RefreshSnapshotAsync();
            await client.GetCoreSnapshotAsync();
            Assert.Null(received[^1].Preview);
            Assert.Equal(plans, engine.PreviewPlansBuilt);
            Assert.Equal(records, engine.CandidateTransitionsRecorded);
            await client.SetProcessSubscriptionAsync(new(true, false, true));
            Assert.True(engine.PreviewPlansBuilt > plans);
            Assert.Null(received[^1].Preview);
            Assert.Equal(records, engine.CandidateTransitionsRecorded);
            client.Dispose();
            built = server.ProcessSnapshotsBuilt;
            plans = engine.PreviewPlansBuilt;
            await runtime.RefreshSnapshotAsync();
            Assert.Equal(built, server.ProcessSnapshotsBuilt);
            Assert.Equal(plans, engine.PreviewPlansBuilt);
        }
    });

    [Fact]
    public void CandidateTransitionsKeepInitialBaselineDiagnosticGateAndSymmetricChanges()
    {
        var engine = new EngineHost("test", Path.Combine(Path.GetTempPath(), "museram-transition-" + Guid.NewGuid().ToString("N")), () => []);
        var family = new ProcessFamilySnapshot("app", "应用", null, new[] { Process(10101) });
        engine.Families = new[] { family };
        var ready = new OptimizationPlan(true, "", new[] { new OptimizationCandidate(family, family.Processes, 90, 100, "") }, OptimizationPlanOutcome.CandidatesFound);
        var paused = new OptimizationPlan(false, "", [], OptimizationPlanOutcome.NoCandidates)
            { CandidateEvaluations = new[] { new CandidateEvaluation("app", "应用", false, 1, 0, new[] { CandidateExclusionReason.Foreground }) } };
        var now = DateTimeOffset.Now;
        var settings = engine.ResolvePreviewSettings();
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.RecordCandidateTransitions(ready, settings, now);
        Assert.Equal(0, engine.CandidateTransitionsRecorded);
        engine.Settings.DiagnosticDataCollectionEnabled = true;
        engine.RecordCandidateTransitions(paused, settings, now);
        Assert.Equal(0, engine.CandidateTransitionsRecorded);
        engine.RecordCandidateTransitions(ready, settings, now);
        Assert.Equal(1, engine.CandidateTransitionsRecorded);
        engine.RecordCandidateTransitions(ready, settings, now);
        Assert.Equal(1, engine.CandidateTransitionsRecorded);
        engine.RecordCandidateTransitions(paused, settings, now);
        Assert.Equal(2, engine.CandidateTransitionsRecorded);
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.RecordCandidateTransitions(ready, settings, now);
        Assert.Equal(2, engine.CandidateTransitionsRecorded);
        engine.Settings.DiagnosticDataCollectionEnabled = true;
        engine.RecordCandidateTransitions(ready, settings, now);
        Assert.Equal(3, engine.CandidateTransitionsRecorded);
        engine.ResetPreviewTransitions();
        engine.RecordCandidateTransitions(paused, settings, now);
        Assert.Equal(3, engine.CandidateTransitionsRecorded);
        engine.FlushCalibrationWrites();
    }

    [Fact]
    public void OverviewAndGlideRecordingGatesPreserveTransitionBaseline()
    {
        var engine = new EngineHost("test", Path.Combine(Path.GetTempPath(), "museram-gates-" + Guid.NewGuid().ToString("N")), () => []);
        var family = new ProcessFamilySnapshot("app", "应用", null, new[] { Process(10101) });
        engine.Families = new[] { family };
        engine.CurrentMemory = new(16UL << 30, 4UL << 30, 75);
        engine.Settings.DiagnosticDataCollectionEnabled = true;
        var ready = new OptimizationPlan(true, "", new[] { new OptimizationCandidate(family, family.Processes, 90, 100, "") }, OptimizationPlanOutcome.CandidatesFound);
        engine.RecordCandidateTransitions(ready, engine.ResolvePreviewSettings(), DateTimeOffset.Now);
        // No idle readiness: the planner removes the seeded ready candidate.
        engine.BuildProcessSnapshot(1, new(true, false, true), true);
        Assert.Equal(0, engine.CandidateTransitionsRecorded);
        var plans = engine.PreviewPlansBuilt;
        engine.BuildProcessSnapshot(2, new(true, true, true, true), true);
        Assert.Equal(plans, engine.PreviewPlansBuilt);
        Assert.Equal(0, engine.CandidateTransitionsRecorded);
        engine.BuildProcessSnapshot(3, new(true, true, true), false);
        Assert.Equal(0, engine.CandidateTransitionsRecorded);
        engine.BuildProcessSnapshot(4, new(true, true, true), true);
        Assert.Equal(1, engine.CandidateTransitionsRecorded);
        engine.BuildProcessSnapshot(5, new(true, true, true), true);
        Assert.Equal(1, engine.CandidateTransitionsRecorded);
        engine.FlushCalibrationWrites();
    }

    [Fact]
    public void RepresentativeSnapshotSizeAndEncodingCost()
    {
        var engine = new EngineHost("test", Path.Combine(Path.GetTempPath(), "museram-size-" + Guid.NewGuid().ToString("N")), () => []);
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.CurrentMemory = new(32UL << 30, 8UL << 30, 75);
        engine.Families = Enumerable.Range(0, 200).Select(i => new ProcessFamilySnapshot("app" + i, "Application 应用 " + i, @"C:\Program Files\Application" + i,
            Enumerable.Range(0, 3).Select(j => Process(10000 + i * 3 + j, @"C:\Program Files\Application" + i + @"\Application.exe")).ToArray())).ToArray();
        engine.Activity = engine.Families.ToDictionary(f => f.Key,
            f => new BackgroundActivity(f.Key, BackgroundActivityState.Idle, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), 100));
        engine.StrictActivity = engine.Activity;
        engine.CandidateIdleReadiness = engine.Families.SelectMany(f => f.Processes).ToDictionary(p => p.ProcessId,
            p => new CandidateIdleReadiness(p.ProcessId, 5, true) { LowActivitySince = DateTimeOffset.Now.AddMinutes(-5) });
        var snapshot = engine.BuildProcessSnapshot(1, new(true, true, true), false);
        var message = Message(snapshot);
        var bytes = EngineMessageCodec.Encode(message);
        Copy(snapshot);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 30; i++) EngineMessageCodec.Encode(message);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds / 30;
        var raw = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(snapshot, ProcessJsonContext.Default.EngineProcessSnapshot);
        started = Stopwatch.GetTimestamp();
        for (var i = 0; i < 30; i++) EngineMessageCodec.Decode(bytes, out _);
        var decodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds / 30;
        output.WriteLine($"200 applications / 600 processes: {bytes.Length} framed bytes, {bytes.Length - 4} UTF-8 JSON bytes; uncompressed payload {raw.Length} bytes; warmed encoding mean {elapsed:F3} ms, decoding {decodeMs:F3} ms (30 iterations).");
        Assert.True(bytes.Length < 200 * 1024, $"Snapshot is {bytes.Length} bytes.");
    }

    private static (EngineHost, Hooks, EngineRuntime) Create(OwnerContext context,
        Func<IReadOnlyList<ProcessSnapshot>>? capture = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-runtime-" + Guid.NewGuid().ToString("N"));
        var engine = new EngineHost("test", directory, capture ?? (() => Array.Empty<ProcessSnapshot>()));
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.Settings.IntelligentCandidateSelection = false;
        engine.Settings.RuntimeProgressPersistenceEnabled = false;
        engine.Settings.AutoOptimization = false;
        engine.Settings.ScheduledOptimizationEnabled = false;
        engine.Settings.GlobalReclaimIntervalEnabled = false;
        engine.Settings.GlobalReclaimStartupDelayEnabled = false;
        engine.Settings.LongIdleOptimizationEnabled = false;
        var hooks = new Hooks();
        var runtime = new EngineRuntime(engine, context) { IsVisible = true };
        engine.ObservationAdvanced += phase =>
        {
            switch (phase)
            {
                case "rules": hooks.AfterRuleStatesObserved(); break;
                case "rebound": hooks.AfterReboundHistoryObserved(); break;
                case "learning": hooks.AfterBenefitLearningObserved(); break;
                case "retry": hooks.AfterLongTermRetryPermissionsUpdated(engine.CurrentMemory); break;
            }
        };
        hooks.Runtime = runtime;
        return (engine, hooks, runtime);
    }

    private static Task OnOwnerThread(Func<OwnerContext, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var context = new OwnerContext();
            SynchronizationContext.SetSynchronizationContext(context);
            context.Post(async _ =>
            {
                try { await action(context); completion.SetResult(); }
                catch (Exception exception) { completion.SetException(exception); }
                finally { context.Finish(); }
            }, null);
            context.Run();
        }) { IsBackground = true };
        thread.Start();
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private sealed class OwnerContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        public int OwnerThread { get; } = Environment.CurrentManagedThreadId;
        public int ForeignPosts;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            if (Environment.CurrentManagedThreadId != OwnerThread) Interlocked.Increment(ref ForeignPosts);
            _queue.Add((callback, state));
        }
        public void Run()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
        }
        public void Finish() => _queue.CompleteAdding();
        public void Dispose() => _queue.Dispose();
    }

    private sealed class Hooks : IEngineObservationHooks, IEngineScheduleHooks, IEngineRunHooks
    {
        public EngineRuntime Runtime { get; set; } = null!;
        public int Samples;
        public int NoGlobalTargets;
        public List<int> CallbackThreads { get; } = new();
        public bool IsBusy => Runtime.IsBusy;
        public void SetBusy(bool busy) => Runtime.SetBusy(busy);
        public IEngineObservationHooks ObservationHooks => throw new InvalidOperationException("Runtime owns observation context.");
        public IEngineRunHooks CreateRunHooks() => this;
        public TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Runtime owns clock.");
        public DateTimeOffset ApplicationRuleMuseRamStartedAt() => throw new InvalidOperationException("Runtime owns clock.");
        public Task<bool> RefreshSnapshotAsync() => Runtime.RefreshSnapshotAsync(true);
        public void AfterRuleStatesObserved() { Samples++; CallbackThreads.Add(Environment.CurrentManagedThreadId); }
        public void AfterReboundHistoryObserved() => CallbackThreads.Add(Environment.CurrentManagedThreadId);
        public void AfterBenefitLearningObserved() => CallbackThreads.Add(Environment.CurrentManagedThreadId);
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory)
        {
            CallbackThreads.Add(Environment.CurrentManagedThreadId);
        }
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Learning disabled.");
        public long LongIdleEpisodeId => 0;
        public string CurrentBuildId => "test";
        public string? TargetDisplayName => null;
        public UiYield YieldForRender() => default;
        public ProcessFamilySnapshot[] ResolveTargetFamilies() => [];
        public bool ConfirmForegroundOptimization(string? targetDisplayName) => false;
        public void ShowNoCandidatesDialog(OptimizationPlan plan, ProcessFamilySnapshot[] targets, string? name) { }
        public void ShowGlobalReclaimNoTargets() => NoGlobalTargets++;
        public string? SummarizeSkipReasons(IReadOnlyList<string> reasons) => null;
        public string Text(string key, params object?[] args) => key;
        public string FormatApplicationRulePlanReason(int count) => "test";
        public void RecordLongIdleOptimization(long episodeId, int succeeded) { }
        public void ReportStatus(string key, params object?[] args) { }
        public void ReportPlan(OptimizationPlan plan) { }
        public void ReportResultFallback(string key) { }
        public void ReportMetric(string metric, long? bytes) { }
        public void ReportResult(EngineHost.OptimizationResultDisplay result) { }
        public void AddHistory(string key, params object?[] args) { }
        public void AddHistoryNested(string key, string nestedKey, IReadOnlyList<object?> args) { }
        public void AddOptimizationResultHistory(string key, long reduction, long net) { }
        public void UpdateApplicationReboundSummary() { }
        public void UpdateMetrics(MemorySnapshot memory) { }
        public void UpdateMonitoringInterval() => Runtime.UpdateMonitoringInterval();
    }
}
