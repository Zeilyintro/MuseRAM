using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

public sealed class EngineProtocolTests(ITestOutputHelper output)
{
    [Fact]
    public void AllMessageKindsRoundTripWithoutSharingObjects()
    {
        var snapshot = Sample();
        EngineMessage[] messages =
        [
            new() { Kind = EngineMessageKind.Hello, Hello = new() },
            new() { Kind = EngineMessageKind.Snapshot, Revision = snapshot.Revision, Snapshot = snapshot },
            new() { Kind = EngineMessageKind.Event, Event = new(EngineEventKind.ConnectionClosing, "关闭 / café 🌱") },
            new() { Kind = EngineMessageKind.Request, RequestId = long.MaxValue, Request = new(EngineRequestKind.GetCoreSnapshot) },
            new() { Kind = EngineMessageKind.Response, RequestId = long.MaxValue, Revision = snapshot.Revision,
                Response = new(EngineResponseStatus.Success, snapshot) },
            new() { Kind = EngineMessageKind.Response, RequestId = 0, Response = new(EngineResponseStatus.Timeout) }
        ];
        foreach (var message in messages)
        {
            var bytes = EngineMessageCodec.Encode(message);
            var result = EngineMessageCodec.Decode(bytes, out var consumed);
            Assert.Equal(EngineDecodeStatus.Success, result.Status);
            Assert.Equal(bytes.Length, consumed);
            Assert.NotSame(message, result.Message);
            Assert.Equal(bytes, EngineMessageCodec.Encode(result.Message!));
        }
        var copy = EngineMessageCodec.Decode(EngineMessageCodec.Encode(messages[1]), out _).Message!.Snapshot!;
        Assert.NotSame(snapshot.Settings, copy.Settings);
        Assert.NotSame(snapshot.Settings.ProtectedPaths, copy.Settings.ProtectedPaths);
        Assert.Equal(ulong.MaxValue, copy.TotalPhysicalBytes);
        Assert.Equal(long.MinValue, copy.CumulativeNetGainBytes);
        Assert.Null(copy.RecentTrimBytes);
        Assert.Equal(0, copy.RecentNetGainBytes);
        Assert.Equal(snapshot.LastResult, copy.LastResult);
        Assert.Equal(snapshot.SampledAt, copy.SampledAt);
        Assert.Equal(snapshot.SessionUptime, copy.SessionUptime);
        Assert.Equal(snapshot.Settings.ProtectedPaths, copy.Settings.ProtectedPaths);
        Assert.NotSame(snapshot.Settings.CustomProfiles[0], copy.Settings.CustomProfiles[0]);
        copy.Settings.CustomProfiles[0].Name = "客户端";
        Assert.Equal("自定义", snapshot.Settings.CustomProfiles[0].Name);
    }

    [Fact]
    public async Task FramingHandlesConcatenationEverySplitAndPartialStreamReads()
    {
        var hello = new EngineMessage { Kind = EngineMessageKind.Hello, Hello = new() };
        var frame = EngineMessageCodec.Encode(hello);
        for (var length = 0; length < frame.Length; length++)
        {
            Assert.Equal(EngineDecodeStatus.NeedMoreData, EngineMessageCodec.Decode(frame.AsSpan(0, length), out var consumed).Status);
            Assert.Equal(0, consumed);
        }
        using var stream = new MemoryStream();
        await EngineMessageCodec.WriteAsync(stream, hello);
        await EngineMessageCodec.WriteAsync(stream, hello);
        var bytes = stream.ToArray();
        Assert.Equal(EngineDecodeStatus.Success, EngineMessageCodec.Decode(bytes, out var first).Status);
        Assert.Equal(frame.Length, first);
        Assert.Equal(EngineDecodeStatus.Success, EngineMessageCodec.Decode(bytes.AsSpan(first), out var second).Status);
        Assert.Equal(frame.Length, second);
        using var chunks = new ChunkStream(bytes);
        Assert.Equal(EngineDecodeStatus.Success, (await EngineMessageCodec.ReadAsync(chunks)).Status);
        Assert.Equal(EngineDecodeStatus.Success, (await EngineMessageCodec.ReadAsync(chunks)).Status);
        Assert.Equal(EngineDecodeStatus.EndOfStream, (await EngineMessageCodec.ReadAsync(chunks)).Status);
        using var truncated = new MemoryStream(frame[..^1]);
        Assert.Equal(EngineDecodeStatus.NeedMoreData, (await EngineMessageCodec.ReadAsync(truncated)).Status);
        foreach (var invalid in new[] { -1, 0, int.MaxValue, EngineMessageCodec.MaximumPayloadBytes + 1 })
        {
            var prefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, invalid);
            Assert.Equal(EngineDecodeStatus.InvalidLength, EngineMessageCodec.Decode(prefix, out _).Status);
            using var badStream = new MemoryStream(prefix);
            Assert.Equal(EngineDecodeStatus.InvalidLength, (await EngineMessageCodec.ReadAsync(badStream)).Status);
        }
        Assert.Equal(EngineDecodeStatus.InvalidMessage, EngineMessageCodec.Decode(new byte[] { 1, 0, 0, 0, 0xff }, out _).Status);
        Assert.Equal(EngineDecodeStatus.InvalidMessage, EngineMessageCodec.Decode(EngineMessageCodec.Encode(new()), out _).Status);
        // Future Hello payloads may be incompatible even at the JSON shape level.
        var future = Encoding.UTF8.GetBytes("{\"ProtocolVersion\":99,\"Kind\":0,\"Hello\":[]} ");
        var futureFrame = new byte[future.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(futureFrame, future.Length);
        future.CopyTo(futureFrame, 4);
        Assert.Equal(EngineDecodeStatus.ProtocolMismatch, EngineMessageCodec.Decode(futureFrame, out _).Status);
    }

    [Fact]
    public Task ServerPublishesOnlyForSubscribersAndCopiesFullStateOnHello() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        {
            runtime.SetBusy(true);
            runtime.SetBusy(false);
            await runtime.RefreshSnapshotAsync();
            Assert.Equal(0, server.SnapshotsBuilt);
            engine.LastOptimizationResult = new(123, -45);
            engine.RecentTrimBytes = 123;
            engine.RecentNetGainBytes = -45;
            engine.CumulativeTrimBytes = 567;
            engine.CumulativeNetGainBytes = -89;
            engine.ActiveOptimizationRunId = "运行-42";
            runtime.RestoredSessionUptime = TimeSpan.FromHours(2);
            // Server-side record of every core snapshot frame actually encoded; the client may coalesce.
            var published = new List<EngineCoreSnapshot>();
            channel.ClientFrameEncoded += (message, _) => { if (message.Snapshot is { } encoded) published.Add(encoded); };
            using var client = new EngineClient(channel, context);
            var snapshots = new List<EngineCoreSnapshot>();
            var first = new TaskCompletionSource<EngineCoreSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.SnapshotReceived += snapshot =>
            {
                Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId);
                snapshots.Add(snapshot);
                first.TrySetResult(snapshot);
            };
            client.Connect();
            var snapshot = await first.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(EngineSnapshotReason.Connected, snapshot.Reason);
            Assert.True(snapshot.TotalPhysicalBytes > 0);
            Assert.True(snapshot.SampledAt <= DateTimeOffset.Now && snapshot.SampledAt > DateTimeOffset.Now.AddMinutes(-1));
            Assert.True(snapshot.SessionUptime >= TimeSpan.FromHours(2));
            Assert.Equal(runtime.MonitoringInterval, snapshot.MonitoringInterval);
            Assert.Equal(new EngineOptimizationResult(123, -45), snapshot.LastResult);
            Assert.Equal("运行-42", snapshot.ActiveOptimizationRunId);
            Assert.Equal(123, snapshot.RecentTrimBytes);
            Assert.Equal(-45, snapshot.RecentNetGainBytes);
            Assert.Equal(567, snapshot.CumulativeTrimBytes);
            Assert.Equal(-89, snapshot.CumulativeNetGainBytes);
            Assert.Equal(engine.MemoryCaps.CappedProcesses.Count, snapshot.MemoryCapCount);
            Assert.Equal(engine.Freezes.FrozenApplications.Count, snapshot.FrozenCount);
            snapshot.Settings.ProtectedPaths.Add("客户端改动");
            snapshot.Settings.AutoOptimization = !engine.Settings.AutoOptimization;
            Assert.DoesNotContain("客户端改动", engine.Settings.ProtectedPaths);
            Assert.NotEqual(snapshot.Settings.AutoOptimization, engine.Settings.AutoOptimization);
            Assert.Equal(0, snapshot.SettingsRevision);
            Assert.True(engine.TryUpdateSettings(settings => settings.ProtectedPaths.Add(@"C:\引擎写入")).Succeeded);
            var response = await client.GetCoreSnapshotAsync();
            Assert.Equal(EngineResponseStatus.Success, response.Status);
            Assert.Equal(1, response.Snapshot!.SettingsRevision);
            Assert.Equal(engine.Settings.ProtectedPaths, response.Snapshot.Settings.ProtectedPaths);
            Assert.DoesNotContain("客户端改动", response.Snapshot.Settings.ProtectedPaths);
            Assert.True(response.Snapshot.Revision > snapshot.Revision);
            await runtime.RefreshSnapshotAsync();
            await engine.RunGlobalReclaimAsync(automatic: false, hooks);
            runtime.SampleMemory();
            runtime.SetBusy(true);
            var final = await client.GetCoreSnapshotAsync();
            Assert.True(final.Snapshot!.IsBusy);
            Assert.Equal(snapshots.Select(s => s.Revision).Distinct().Count(), snapshots.Count);
            Assert.True(snapshots.Zip(snapshots.Skip(1)).All(pair => pair.First.Revision < pair.Second.Revision));
            Assert.Contains(published, s => s.Reason == EngineSnapshotReason.Observation);
            Assert.Contains(published, s => s.Reason == EngineSnapshotReason.MemorySample);
            Assert.Contains(published, s => s.Reason == EngineSnapshotReason.OptimizationCompleted && !s.IsBusy);
            Assert.True(published.Zip(published.Skip(1)).All(pair => pair.First.Revision < pair.Second.Revision));
            var bytes = EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Snapshot,
                Revision = final.Snapshot.Revision, Snapshot = final.Snapshot });
            output.WriteLine($"Representative snapshot: {bytes.Length} framed bytes; {bytes.Length - 4} UTF-8 JSON bytes.");
            client.Dispose();
            var built = server.SnapshotsBuilt;
            runtime.SetBusy(false);
            runtime.SampleMemory();
            Assert.Equal(built, server.SnapshotsBuilt);
        }
    });

    [Fact]
    public Task HelloBeforeRuntimeStartHasMemoryWithoutStartingObservation() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            var received = new TaskCompletionSource<EngineCoreSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.SnapshotReceived += snapshot => received.TrySetResult(snapshot);
            client.Connect();
            var snapshot = await received.Task;
            Assert.Equal(0, hooks.Samples);
            Assert.Equal(0UL, engine.CurrentMemory.TotalPhysicalBytes);
            Assert.True(snapshot.TotalPhysicalBytes > 0);
            Assert.Equal(snapshot.TotalPhysicalBytes - snapshot.AvailablePhysicalBytes, snapshot.UsedPhysicalBytes);
            Assert.True(snapshot.SampledAt > DateTimeOffset.Now.AddMinutes(-1));
            Assert.NotNull(snapshot.Settings);
            Assert.Equal("RuntimeNotRun", snapshot.LastResultFallbackKey);
            Assert.Equal(1, server.SnapshotsBuilt);
        }
    });

    [Fact]
    public Task SettingsRevisionDoesNotAdvanceWhenSaveFails() => OnOwnerThread(context =>
    {
        var (engine, _, runtime) = Create(context);
        using (runtime)
        {
            Assert.True(engine.TryUpdateSettings(settings => settings.LanguageCode = "en").Succeeded);
            Assert.Equal(1, engine.SettingsRevision);
            // Hold the actual destination exclusively so the next real store write fails.
            var path = engine.SettingsStore.SettingsFile;
            using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.False(engine.TryUpdateSettings(settings => settings.LanguageCode = "zh-CN").Succeeded);
                Assert.Equal(1, engine.SettingsRevision);
                Assert.Equal("en", engine.Settings.LanguageCode);
            }
            Assert.True(engine.TryUpdateSettings(settings => settings.LanguageCode = "zh-CN").Succeeded);
            Assert.Equal(2, engine.SettingsRevision);
            // Existing startup/import paths write through the store, then adopt the committed object.
            var direct = engine.Settings.DeepClone();
            direct.LanguageCode = "en";
            engine.SettingsStore.Save(direct);
            engine.Settings = direct;
            Assert.Equal(3, engine.SettingsRevision);
            engine.Settings = direct.DeepClone();
            Assert.Equal(3, engine.SettingsRevision);
            return Task.CompletedTask;
        }
    });

    [Fact]
    public Task RequestsPairOutOfOrderAndCloseAndTimeoutHaveExplicitResults() => OnOwnerThread(async context =>
    {
        using var channel = new LoopbackEngineChannel(context);
        using var client = new EngineClient(channel, context);
        var requests = new List<EngineMessage>();
        channel.HostReceived += decoded =>
        {
            Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId);
            if (decoded.Message!.Kind == EngineMessageKind.Hello)
            {
                channel.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() });
                channel.SendToClient(new() { Kind = EngineMessageKind.Snapshot, Revision = 0,
                    Snapshot = new() { Revision = 0, Reason = EngineSnapshotReason.Connected, Settings = new() } });
                return;
            }
            requests.Add(decoded.Message!);
            if (requests.Count != 2) return;
            foreach (var request in requests.AsEnumerable().Reverse())
                channel.SendToClient(new() { Kind = EngineMessageKind.Response, RequestId = request.RequestId,
                    Revision = request.RequestId!.Value, Response = new(EngineResponseStatus.Success, new() { Revision = request.RequestId!.Value }) });
        };
        await client.ConnectAsync();
        var a = client.GetCoreSnapshotAsync();
        var b = client.GetCoreSnapshotAsync();
        Assert.Equal(1, (await a).Snapshot!.Revision);
        Assert.Equal(2, (await b).Snapshot!.Revision);
        Assert.Equal(EngineResponseStatus.Timeout, (await client.GetCoreSnapshotAsync(TimeSpan.FromMilliseconds(20))).Status);
        var pending = client.GetCoreSnapshotAsync();
        channel.Dispose();
        Assert.Equal(EngineResponseStatus.ChannelClosed, (await pending).Status);
        Assert.Equal(EngineResponseStatus.ChannelClosed, (await client.GetCoreSnapshotAsync()).Status);
    });

    [Fact]
    public Task IncompatibleHelloReturnsAnExplicitHandshakeResult() => OnOwnerThread(async context =>
    {
        var (engine, hooks, runtime) = Create(context);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        {
            var hello = new EngineMessage { Kind = EngineMessageKind.Hello, ProtocolVersion = 99, Hello = new() };
            Assert.Equal(EngineDecodeStatus.ProtocolMismatch,
                EngineMessageCodec.Decode(EngineMessageCodec.Encode(hello), out _).Status);
            var reply = new TaskCompletionSource<EngineMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Connect(context, decoded => reply.TrySetResult(decoded.Message!), () => { });
            channel.SendToHost(hello);
            Assert.Equal(EngineResponseStatus.ProtocolMismatch, (await reply.Task).Hello!.Status);
            Assert.Equal(0, server.SnapshotsBuilt);
        }
    });

    [Fact]
    public void CoreProjectionPreservesOriginalFormattingAndUsesSampleTime()
    {
        var snapshot = new EngineCoreSnapshot
        {
            AvailablePhysicalBytes = 3UL * 1024 * 1024 * 1024,
            UsedPhysicalBytes = 5UL * 1024 * 1024 * 1024,
            TotalPhysicalBytes = 8UL * 1024 * 1024 * 1024,
            LoadPercent = 63, CommitLimitBytes = 16UL * 1024 * 1024 * 1024,
            CommittedBytes = 7UL * 1024 * 1024 * 1024, CommitLoadPercent = 43.75,
            SampledAt = new DateTimeOffset(2026, 12, 6, 10, 11, 12, TimeSpan.FromHours(8))
        };
        var state = new AppState();
        ulong? previous = snapshot.AvailablePhysicalBytes + 1024;
        MainWindow.ProjectCoreMetrics(state, snapshot, ref previous);
        Assert.Equal("63%", state.MemoryUsage);
        Assert.Equal(63, state.MemoryLoadPercent);
        Assert.Equal(DisplayFormat.Bytes(snapshot.AvailablePhysicalBytes), state.AvailableMemory);
        Assert.Equal(DisplayFormat.Bytes(snapshot.UsedPhysicalBytes), state.UsedMemory);
        Assert.Equal($"{DisplayFormat.Bytes(snapshot.UsedPhysicalBytes)} / {DisplayFormat.Bytes(snapshot.TotalPhysicalBytes)}", state.PhysicalMemorySummary);
        Assert.Equal(43.75, state.CommitLoadPercent);
        Assert.Equal(snapshot.TotalPhysicalBytes, state.TotalPhysicalBytes);
        Assert.Equal(snapshot.UsedPhysicalBytes, state.UsedPhysicalBytes);
        Assert.Equal($"{DisplayFormat.Bytes(snapshot.CommittedBytes)} / {DisplayFormat.Bytes(snapshot.CommitLimitBytes)}", state.CommittedMemorySummary);
        Assert.Equal("-1.0 KB", state.MemoryChange);
        Assert.Equal(snapshot.SampledAt.LocalDateTime.ToString("HH:mm:ss"), state.LastUpdated);
        Assert.Equal(snapshot.AvailablePhysicalBytes, previous);
        previous = null;
        state.MemoryChange = "initial";
        MainWindow.ProjectCoreMetrics(state, snapshot, ref previous);
        Assert.Equal("initial", state.MemoryChange);
    }

    [Fact]
    public async Task SeparateHostAndClientContextsOwnTheirCallbacks()
    {
        using var host = new ThreadContext();
        using var ui = new ThreadContext();
        using var channel = new LoopbackEngineChannel(host);
        var hostThread = 0;
        var uiThread = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.HostReceived += decoded =>
        {
            hostThread = Environment.CurrentManagedThreadId;
            Assert.Equal(host.ThreadId, hostThread);
            channel.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() });
        };
        channel.Connect(ui, decoded =>
        {
            uiThread = Environment.CurrentManagedThreadId;
            done.TrySetResult();
        }, () => { });
        Assert.True(channel.SendToHost(new() { Kind = EngineMessageKind.Hello, Hello = new() }));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ui.ThreadId, uiThread);
        Assert.NotEqual(hostThread, uiThread);
    }

    private sealed class ThreadContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        private readonly Thread _thread;
        public int ThreadId => _thread.ManagedThreadId;
        public ThreadContext()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable()) callback(state);
            }) { IsBackground = true };
            _thread.Start();
        }
        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));
        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(2));
            _queue.Dispose();
        }
    }

    private static EngineCoreSnapshot Sample() => new()
    {
        Revision = long.MaxValue, SampledAt = DateTimeOffset.UtcNow, Reason = EngineSnapshotReason.Optimization,
        TotalPhysicalBytes = ulong.MaxValue, AvailablePhysicalBytes = 0, UsedPhysicalBytes = ulong.MaxValue,
        LoadPercent = 0, CommittedBytes = 1UL << 63, CommitLimitBytes = ulong.MaxValue, CommitLoadPercent = 50.5,
        IsBusy = true, ActiveOptimizationRunId = "优化🌱", SessionUptime = TimeSpan.FromDays(1234),
        MonitoringInterval = TimeSpan.FromSeconds(3), LastResult = new(long.MaxValue, long.MinValue),
        LastResultFallbackKey = "中文-备用", RecentTrimBytes = null, RecentNetGainBytes = 0,
        CumulativeTrimBytes = long.MaxValue, CumulativeNetGainBytes = long.MinValue, SettingsRevision = 42,
        Settings = new() { ProtectedPaths = ["C:/中文/🌱", ""], SidebarWidth = null, WindowWidth = 0,
            ApplicationProtectionRules = null, ApplicationOptimizationRules = [], FirstBootStableReviewBootUtcTicks = long.MaxValue,
            CustomProfiles = [new() { Id = "custom", Name = "自定义", Settings = OptimizationSettings.For(OptimizationProfile.Turbo) }],
            CustomStableStateSuppressionProfiles = [new() { Id = "stable", Name = "稳定" }] },
        MemoryCapCount = 0, FrozenCount = int.MaxValue
    };

    private sealed class ChunkStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken);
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
