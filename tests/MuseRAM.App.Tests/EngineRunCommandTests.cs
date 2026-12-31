using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class EngineRunCommandTests
{
    [Fact]
    public void AllRunContractsRoundTripThroughFramedJson()
    {
        var target = new OptimizationTargetIdentity("app", "应用", @"C:\app.exe", new[] { @"C:\app.exe" });
        var plan = new EnginePlanSummary(OptimizationPlanOutcome.NoCandidates, 3,
            new[] { CandidateExclusionReason.Protected });
        var args = Enum.GetValues<EngineArgumentKind>().Select(kind => new EngineTextArgument(kind, "PlanNoCandidates", -123, 1.25)).ToArray();
        var messages = new List<EngineMessage>();
        foreach (var kind in new[] { EngineRequestKind.Optimize, EngineRequestKind.GlobalReclaim })
            messages.Add(new() { Kind = EngineMessageKind.Request, RequestId = 7, Request = new(kind, new(target, true)) });
        foreach (var code in Enum.GetValues<EngineRunResultCode>())
            messages.Add(new() { Kind = EngineMessageKind.Response, RequestId = 7,
                Response = new(EngineResponseStatus.Success, Run: new(code, target, "应用", plan)) });
        foreach (var code in Enum.GetValues<EngineEventKind>())
            messages.Add(new() { Kind = EngineMessageKind.Event,
                Event = new(code, "OptimizationProgressFormat", args, plan, -42, new(123, -45), "run", EngineRunResultCode.Completed) });
        foreach (var message in messages)
        {
            var frame = EngineMessageCodec.Encode(message);
            var decoded = EngineMessageCodec.Decode(frame, out var consumed);
            Assert.Equal(EngineDecodeStatus.Success, decoded.Status);
            Assert.Equal(frame.Length, consumed);
            Assert.Equal(frame, EngineMessageCodec.Encode(decoded.Message!));
        }
    }

    [Theory]
    [InlineData(UiLanguage.ChineseSimplified)]
    [InlineData(UiLanguage.English)]
    public void TypedArgumentsPreserveEveryCurrentStatusFormat(UiLanguage language)
    {
        var texts = UiTextCatalog.For(language);
        var cases = new (string Key, object?[] Arguments)[]
        {
            ("OptimizationPreparing", []), ("SelectedApplicationNoLongerRunning", []),
            ("ForegroundOptimizationEnhancedSafetyBlocked", []), ("OptimizationAfterUnavailable", []),
            ("OptimizationProgressFormat", [1, 12]), ("OptimizationRunStatusFormat", [2, 3, 4, 5]), ("OptimizationWithSystemCleanFormat", [3, "+120 MB", "+372 MB"]),
            ("StatusMemoryUnavailable", []), ("StatusRefreshSkippedFormat", ["sample error"]),
            ("GlobalReclaimProgressFormat", [1, 12]), ("GlobalReclaimCompletedFormat", [3, 4, 5]),
            ("GlobalReclaimSystemCleanFormat", [3, 4, 5, "372 MB", "0 MB", 0]),
            ("GlobalReclaimSystemCleanFailedFormat", [3, 4, 5, "372 MB", "0 MB", 1])
        };
        foreach (var (key, arguments) in cases)
            Assert.Equal(string.Format(texts[key], arguments), string.Format(texts[key],
                arguments.Select(EngineTextArgument.From).Select(arg => arg.Format(k => texts[k])).ToArray()));
        Assert.Equal("literal", new EngineTextArgument(EngineArgumentKind.Text, "literal").Format(k => texts[k]));
        Assert.Equal(1.25, new EngineTextArgument(EngineArgumentKind.Double, Double: 1.25).Format(k => texts[k]));
        Assert.Equal(texts["PlanNoCandidates"], new EngineTextArgument(EngineArgumentKind.ResourceKey, "PlanNoCandidates").Format(k => texts[k]));
        Assert.Equal(MuseRAM.Engine.DisplayFormat.Bytes(123), new EngineTextArgument(EngineArgumentKind.Bytes, Int64: 123).Format(k => texts[k]));
        Assert.Equal(MuseRAM.Engine.DisplayFormat.SignedBytes(-123), new EngineTextArgument(EngineArgumentKind.SignedBytes, Int64: -123).Format(k => texts[k]));
    }

    [Fact]
    public void RulePlanChineseSentencesStayIdentical()
    {
        var texts = UiTextCatalog.For(UiLanguage.ChineseSimplified);
        Assert.Equal("应用优化规则找到 3 个目标。", string.Format(texts["ApplicationRulePlanCandidatesFormat"], 3));
        Assert.Equal("应用优化规则当前没有可处理目标。", texts["ApplicationRulePlanNoCandidates"]);
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void ByteFormatsAreIdenticalToOriginalExpressions(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (var bytes in new long[] { long.MinValue + 1, -1073741824, -1, 0, 1, 1048575, 1048576, 1073741823, 1073741824, long.MaxValue })
            {
                string Original(long number)
                {
                    var value = Math.Max(0, number);
                    return value >= 1024L * 1024 * 1024 ? $"{value / (1024d * 1024 * 1024):0.0} GB" : $"{value / (1024d * 1024):0} MB";
                }
                Assert.Equal(Original(bytes), MuseRAM.Engine.DisplayFormat.Bytes(bytes));
                Assert.Equal(bytes >= 0 ? $"+{Original(bytes)}" : $"-{Original(Math.Abs(bytes))}", MuseRAM.Engine.DisplayFormat.SignedBytes(bytes));
            }
            foreach (var bytes in new ulong[] { 0, 1, 1073741823, 1073741824, ulong.MaxValue })
                Assert.Equal(bytes >= 1024UL * 1024 * 1024 ? $"{bytes / (1024d * 1024 * 1024):0.0} GB" : $"{bytes / (1024d * 1024):0} MB", MuseRAM.Engine.DisplayFormat.Bytes(bytes));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData(UiLanguage.ChineseSimplified)]
    [InlineData(UiLanguage.English)]
    public void EngineHistoryLogTextMatchesOriginalForEveryRunHistoryKey(UiLanguage language)
    {
        foreach (var key in new[] { "HistoryScheduledOptimizationFormat", "HistoryApplicationRuleOptimizationFormat",
                     "HistoryLongIdleOptimizationFormat", "HistoryManualOptimizationFormat", "HistoryAutomaticOptimizationFormat" })
        {
            var entries = new[]
            {
                ActivityHistoryEntry.Create(key, [string.Empty], "OptimizationResultFormat", ["123 MB", "-45 MB"]),
                ActivityHistoryEntry.Create(key, [string.Empty], "OptimizationNoSuccessfulRequests", []),
                ActivityHistoryEntry.Create(key, [string.Empty], "OptimizationNoSuccessfulRequestsWithReason", [3, "reason"])
            };
            foreach (var entry in entries) Assert.Equal(entry.Format(language), RunHistoryText.Format(entry, language));
        }
        foreach (var key in new[] { "PlanCandidatesFormat", "PlanLowPressure", "PlanNoCandidates" })
        {
            var entry = ActivityHistoryEntry.Create(key, [3]);
            Assert.Equal(entry.Format(language), RunHistoryText.Format(entry, language));
        }
        foreach (var (reason, key) in new[] { ("应用已切换到前台：app", "SkipReasonForeground"),
                     ("应用已有可见或最小化窗口", "SkipReasonVisibleWindow"), ("PID 已属于另一个进程", "SkipReasonIdentity") })
        {
            Assert.Equal(key, RunHistoryText.Classify(reason));
            Assert.Equal(UiTextCatalog.For(language)[key], RunHistoryText.SummarizeSkipReasons([reason], language));
        }
        Assert.Equal("unknown", RunHistoryText.SummarizeSkipReasons(["unknown"], language));
    }

    [Fact]
    public Task ForegroundConfirmationReturnsClearsBusyAndRechecksTarget() => OnOwnerThread(async context =>
    {
        var process = Process(foreground: true);
        IReadOnlyList<ProcessSnapshot> processes = new[] { process };
        var (engine, runtime) = Create(context, () => processes);
        using (runtime)
        {
            var target = new OptimizationTargetIdentity("missing-key", "App", process.ExecutablePath);
            engine.Settings.DiagnosticDataCollectionEnabled = true;
            var trims = 0;
            engine.TrimProcessOverride = (_, _, _, _) => { trims++; throw new InvalidOperationException("No trim expected."); };
            var first = await runtime.OptimizeAsync(new(target));
            Assert.Equal(EngineRunResultCode.NeedsForegroundConfirmation, first.Code);
            Assert.Equal(target, first.Target);
            Assert.False(runtime.IsBusy);
            Assert.Empty(engine.ActivityHistory);
            Assert.Equal("RuntimeNotRun", engine.LastResultFallbackKey);
            processes = [];
            var gone = await runtime.OptimizeAsync(new(target, true));
            Assert.Equal(EngineRunResultCode.TargetGone, gone.Code);
            Assert.False(runtime.IsBusy);
            Assert.Equal(0, trims);
            processes = new[] { process };
            // The settings must also be rechecked after the UI has confirmed.
            engine.Settings.EnhancedSafety = true;
            var blocked = await runtime.OptimizeAsync(new(target, true));
            Assert.Equal(EngineRunResultCode.ForegroundBlocked, blocked.Code);
            engine.Settings.EnhancedSafety = false;
            engine.TrimProcessOverride = (_, _, _, allow) =>
            {
                Assert.True(allow);
                trims++;
                return Task.FromResult(new TrimResult(process.ProcessId, false, 0, 0, "skip") { Skipped = true });
            };
            var confirmed = await runtime.OptimizeAsync(new(target, true));
            // After confirmation the planner sees the foreground permission and the selected-application
            // relaxations (fixed 2026-12-07; before, planning used the pre-confirmation settings and
            // always returned NoCandidates for a foreground target).
            Assert.Equal(EngineRunResultCode.Completed, confirmed.Code);
            Assert.Equal(1, trims);
            Assert.False(runtime.IsBusy);
            processes = new[] { process with { IsForeground = false } };
            engine.TrimProcessOverride = (_, _, _, allow) =>
            {
                Assert.False(allow); // Current background state, without stale foreground permission.
                trims++;
                return Task.FromResult(new TrimResult(process.ProcessId, false, 0, 0, "skip", Skipped: true));
            };
            Assert.Equal(EngineRunResultCode.Completed, (await runtime.OptimizeAsync(new(target, true))).Code);
            Assert.Equal(2, trims);
        }
    });

    [Fact]
    public Task NoCandidatesNoTargetsBusyAndEventsUseActualClient() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => []);
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            var events = new List<EngineEvent>();
            client.EventReceived += item => { Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId); events.Add(item); };
            client.Connect();
            Assert.Equal(EngineResponseStatus.Success, (await client.GetCoreSnapshotAsync()).Status);
            var result = await client.OptimizeAsync(new());
            Assert.Equal(EngineRunResultCode.NoCandidates, result.Run!.Code);
            Assert.False(runtime.IsBusy);
            Assert.Single(engine.ActivityHistory);
            Assert.Equal("PlanNoCandidates", engine.HistoryStore.Load()[0].ResourceKey);
            // The refresh inside the run also reports observation changes; the run events keep their exact order.
            var observation = new[] { EngineEventKind.RuleStatesChanged, EngineEventKind.ReboundHistoryChanged, EngineEventKind.BenefitLearningChanged };
            Assert.Equal(new[] { EngineEventKind.RunStarted, EngineEventKind.Status, EngineEventKind.Plan,
                EngineEventKind.ResultFallback, EngineEventKind.HistoryAdded, EngineEventKind.RunCompleted },
                events.Select(item => item.Code).Where(code => !observation.Contains(code)));
            Assert.Equal(EngineRunResultCode.NoCandidates, events.Last().RunResult);
            events.Clear();
            Assert.Equal(EngineRunResultCode.NoTargets, (await client.GlobalReclaimAsync()).Run!.Code);
            runtime.SetBusy(true);
            var eventCount = events.Count;
            Assert.Equal(EngineRunResultCode.Busy, (await client.OptimizeAsync(new())).Run!.Code);
            Assert.Equal(EngineRunResultCode.Busy, (await client.GlobalReclaimAsync()).Run!.Code);
            Assert.Equal(eventCount, events.Count);
            runtime.SetBusy(false);
        }
    });

    [Fact]
    public Task AutomaticRunWithoutClientWritesHistoryAndBuildsNoProtocolEvents() => OnOwnerThread(async context =>
    {
        var process = Process(false);
        var (engine, runtime) = Create(context, () => new[] { process });
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        {
            engine.Settings.DiagnosticDataCollectionEnabled = true;
            var trims = 0;
            engine.TrimProcessOverride = (_, _, _, _) =>
            {
                trims++;
                return Task.FromResult(new TrimResult(process.ProcessId, false, 0, 0, "应用已切换到前台") { Skipped = true });
            };
            var families = ApplicationFamilyGrouper.Group(new[] { process });
            var settings = engine.Settings.ResolveOptimizationSettings(false);
            engine.CandidateIdleTracker.Observe(families, settings, DateTimeOffset.Now.AddMinutes(-10));
            engine.CandidateIdleTracker.Observe(families, settings, DateTimeOffset.Now.AddMinutes(-9));
            engine.Settings.ScheduledOptimizationEnabled = true;
            engine.ScheduledOptimizationAnchor = DateTimeOffset.UtcNow.AddDays(-1);
            Assert.True(await runtime.RefreshSnapshotAsync());
            Assert.True(trims > 0);
            Assert.False(runtime.IsBusy);
            Assert.Single(engine.ActivityHistory);
            Assert.Single(engine.HistoryStore.Load());
            var language = UiLanguageCatalog.FromCode(engine.Settings.LanguageCode);
            Assert.Contains(engine.ActivityHistory[0].Format(language), File.ReadAllText(engine.DiagnosticLog.LogFile));
            engine.FlushCalibrationWrites();
            Assert.Equal(0, server.EventsBuilt);
            Assert.Equal(0, server.SnapshotsBuilt);
        }
    });

    [Fact]
    public Task AutomaticNoTargetsDoesNotCallAnyDisplayFactory() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => []);
        using (runtime)
        {
            engine.Settings.GlobalReclaimIntervalEnabled = true;
            engine.GlobalReclaimIntervalAnchor = DateTimeOffset.UtcNow.AddDays(-1);
            Assert.True(await runtime.RefreshSnapshotAsync());
            Assert.False(runtime.IsBusy);
            Assert.Empty(engine.ActivityHistory);
        }
    });

    [Fact]
    public void LegacyRuleSkipProgressLoadsAndDisplaysVerbatimAndCodeProgressRoundTrips()
    {
        var process = Process(false);
        var family = ApplicationFamilyGrouper.Group(new[] { process });
        var rule = new ApplicationOptimizationRule
        {
            Id = "compat", Targets = new() { new() { TargetType = ApplicationOptimizationTargetType.Executable, Path = process.ExecutablePath! } }
        };
        var now = DateTimeOffset.UtcNow;
        var original = new ApplicationOptimizationRuleRuntime();
        original.ObserveWorkingSet(rule, family);
        var baseline = Assert.Single(original.CaptureProgress(new[] { rule }, now));
        var legacy = baseline with { LastSkippedReason = "旧版跳过原因：保留原句" };
        // Serialize the old schema without either new field.
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(legacy))!;
        node.AsObject().Remove("LastSkippedReasonCode");
        node.AsObject().Remove("LastSkippedReasonArguments");
        var loaded = node.Deserialize<ApplicationOptimizationRuleTargetProgress>()!;
        var restored = new ApplicationOptimizationRuleRuntime();
        restored.RestoreProgress(new[] { loaded }, new[] { rule }, family, now);
        var state = restored.GetTargetState(rule, rule.Targets[0]);
        Assert.Equal(legacy.LastSkippedReason, state.LastSkippedReason);
        foreach (var language in Enum.GetValues<UiLanguage>())
            Assert.Equal(legacy.LastSkippedReason, EngineRuleText.FormatSkip(state.LastSkippedReasonCode,
                state.LastSkippedReasonArguments, state.LastSkippedReason, language));
        state.LastSkippedReasonCode = "ApplicationRuleSkipProtected";
        state.LastSkippedReasonArguments = [];
        var encoded = JsonSerializer.Serialize(restored.CaptureProgress(new[] { rule }, now));
        var coded = JsonSerializer.Deserialize<ApplicationOptimizationRuleTargetProgress[]>(encoded)!;
        var again = new ApplicationOptimizationRuleRuntime();
        again.RestoreProgress(coded, new[] { rule }, family, now);
        var next = again.GetTargetState(rule, rule.Targets[0]);
        Assert.Equal("ApplicationRuleSkipProtected", next.LastSkippedReasonCode);
        foreach (var language in Enum.GetValues<UiLanguage>())
            Assert.Equal(UiTextCatalog.For(language)["ApplicationRuleSkipProtected"], EngineRuleText.FormatSkip(
                next.LastSkippedReasonCode, next.LastSkippedReasonArguments, next.LastSkippedReason, language));
    }

    [Fact]
    public Task RuleSkipWritesCodesToExecutionStateAndPersistedProgress() => OnOwnerThread(async context =>
    {
        var process = Process(true);
        var (engine, runtime) = Create(context, () => new[] { process });
        using (runtime)
        {
            var rule = new ApplicationOptimizationRule
            {
                Id = "skip-code", Enabled = true, DelayTriggerEnabled = true, DelayMinutes = 0,
                WorkingSetTriggerEnabled = false,
                Targets = new() { new() { TargetType = ApplicationOptimizationTargetType.Executable, Path = process.ExecutablePath! } }
            };
            engine.Settings.ApplicationOptimizationRules = new() { rule };
            runtime.RestoredSessionUptime = TimeSpan.FromDays(1);
            Assert.True(await runtime.RefreshSnapshotAsync());
            var state = engine.ApplicationRuleStates[rule.Id];
            Assert.Null(state.LastSkippedReason);
            Assert.NotNull(state.LastSkippedReasonCode);
            Assert.StartsWith("ApplicationRuleSkip", state.LastSkippedReasonCode);
            engine.Settings.RuntimeProgressPersistenceEnabled = true;
            engine.SaveRuntimeProgressIfDue(runtime, force: true);
            var stored = engine.RuntimeProgressStore.LoadWithStatus(DateTimeOffset.UtcNow).Progress!;
            Assert.Equal(state.LastSkippedReasonCode, Assert.Single(stored.ApplicationRuleTargets!).LastSkippedReasonCode);
        }
    });

    [Fact]
    public Task LongCommandDoesNotUseQueryTimeoutAndDisconnectDoesNotCancelExecution() => OnOwnerThread(async context =>
    {
        var process = Process(false);
        var (engine, runtime) = Create(context, () => new[] { process });
        using (runtime)
        using (var channel = new LoopbackEngineChannel(context))
        using (var server = new EngineProtocolServer(engine, runtime, channel))
        using (var client = new EngineClient(channel, context))
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<TrimResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.TrimProcessOverride = (_, _, _, _) => { entered.TrySetResult(); return release.Task; };
            client.Connect();
            await client.GetCoreSnapshotAsync();
            var pending = client.OptimizeAsync(new(new("app", "App", process.ExecutablePath)));
            await entered.Task;
            await Task.Delay(TimeSpan.FromMilliseconds(5200));
            Assert.False(pending.IsCompleted);
            Assert.Equal(EngineRunResultCode.Busy, (await client.GlobalReclaimAsync()).Run!.Code);
            client.Dispose();
            Assert.Equal(EngineResponseStatus.ChannelClosed, (await pending).Status);
            Assert.True(runtime.IsBusy);
            release.SetResult(new(process.ProcessId, false, 0, 0, "skip", Skipped: true));
            await runtime.DrainRefreshAsync();
            Assert.False(runtime.IsBusy);
            Assert.Single(engine.HistoryStore.Load());
        }
    });

    [Fact]
    public Task CaptureFailureReturnsSnapshotUnavailableAndThrowingTrimReturnsFailed() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => throw new InvalidOperationException("capture failure"));
        using (runtime)
        {
            Assert.Equal(EngineRunResultCode.SnapshotUnavailable, (await runtime.OptimizeAsync(new())).Code);
            Assert.Equal(EngineRunResultCode.SnapshotUnavailable, (await runtime.GlobalReclaimAsync()).Code);
            Assert.False(runtime.IsBusy);
        }
        var process = Process(false);
        var (second, secondRuntime) = Create(context, () => new[] { process });
        using (secondRuntime)
        {
            second.TrimProcessOverride = (_, _, _, _) => throw new InvalidOperationException("trim failure");
            Assert.Equal(EngineRunResultCode.Failed, (await secondRuntime.OptimizeAsync(new())).Code);
            Assert.False(secondRuntime.IsBusy);
        }
    });

    [Fact]
    public Task SuccessfulCommandsPublishMetricsAndResultAndKeepHostYield() => OnOwnerThread(async context =>
    {
        var process = Process(false);
        var (engine, unusedRuntime) = Create(context, () => new[] { process });
        unusedRuntime.Dispose();
        var yields = 0;
        using var runtime = new EngineRuntime(engine, context, yieldForRender: () =>
            new UiYield(continuation => context.Post(_ => { yields++; continuation(); }, null)));
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(engine, runtime, channel);
        using var client = new EngineClient(channel, context);
        var events = new List<EngineEvent>();
        client.EventReceived += events.Add;
        engine.TrimProcessOverride = (_, _, _, _) => Task.FromResult(new TrimResult(process.ProcessId, true,
            512L * 1024 * 1024, 256L * 1024 * 1024, null) { HasReliableWorkingSetMeasurement = true });
        client.Connect();
        await client.GetCoreSnapshotAsync();
        Assert.Equal(EngineRunResultCode.Completed, (await client.OptimizeAsync(new())).Run!.Code);
        Assert.Equal(3, yields);
        Assert.NotNull(engine.LastOptimizationResult);
        Assert.Equal(256L * 1024 * 1024, engine.RecentTrimBytes);
        Assert.Contains(events, item => item.Code == EngineEventKind.Metric && item.Detail == "RecentTrim" && item.Bytes == engine.RecentTrimBytes);
        Assert.Contains(events, item => item.Code == EngineEventKind.Result && item.Result!.WorkingSetReductionBytes == engine.RecentTrimBytes);
        Assert.Contains(events, item => item.Code == EngineEventKind.ApplicationReboundSummary);
        Assert.Contains(events, item => item.Code == EngineEventKind.HistoryAdded);
        Assert.Equal(events.First().RunId, events.Last().RunId);
        Assert.Equal(EngineEventKind.RunCompleted, events.Last().Code);
        Assert.Equal(EngineRunResultCode.Completed, (await client.GlobalReclaimAsync()).Run!.Code);
        Assert.Equal(4, yields);
        Assert.Contains(events, item => item.Code == EngineEventKind.ResultFallback && item.Detail == "GlobalReclaimRecorded");
        Assert.False(runtime.IsBusy);
    });

    [Fact]
    public Task ProtectedTargetIsResolvedFromExecutableIdentityAndYieldFailureClearsBusy() => OnOwnerThread(async context =>
    {
        var process = Process(false);
        var (engine, runtime) = Create(context, () => new[] { process });
        using (runtime)
        {
            await runtime.RefreshSnapshotAsync();
            var family = engine.Families.Single();
            var identity = new OptimizationTargetIdentity(family.Key, family.DisplayName,
                ProtectedExecutablePaths: new[] { process.ExecutablePath! });
            Assert.Single(engine.ResolveOptimizationTarget(identity));
            Assert.Empty(engine.ResolveOptimizationTarget(identity with { FamilyKey = "gone", ProtectedExecutablePaths = new[] { @"C:\gone.exe" } }));
            Assert.Equal(EngineRunResultCode.TargetGone, (await runtime.OptimizeAsync(new(identity with
                { FamilyKey = "gone", ProtectedExecutablePaths = new[] { @"C:\gone.exe" } }))).Code);
        }
        using var failingRuntime = new EngineRuntime(engine, context,
            yieldForRender: () => throw new InvalidOperationException("host yield failed"));
        Assert.Equal(EngineRunResultCode.Failed, (await failingRuntime.OptimizeAsync(new())).Code);
        Assert.False(failingRuntime.IsBusy);
    });

    private sealed class FakeCleaner : ISystemCleaner
    {
        public SystemCleanReadings Readings { get; set; } = new(400L << 20, 0, 54L << 20, 5L << 30, 100L << 20, 1 << 20, 100L << 20, 16L << 30);
        public List<SystemCleanItems> Cleaned { get; } = [];
        public SystemCleanItems Failing { get; set; }
        public int Reads { get; private set; }
        public SystemCleanReadings Read(long total, long? registry) { Reads++; return Readings with { Registry = registry }; }
        public SystemCleanResult Clean(SystemCleanItems item)
        {
            Cleaned.Add(item);
            return Failing.HasFlag(item) ? new(item, false, null, "0xC0000061")
                : new(item, true, item == SystemCleanItems.Registry ? null : 300L << 20);
        }
    }

    [Fact]
    public Task SystemCleanIsOffByDefaultAndReadsNothing() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => [Process(false)]);
        using (runtime)
        {
            var cleaner = new FakeCleaner();
            engine.SystemCleaner = cleaner;
            engine.TrimProcessOverride = (process, _, _, _) => Task.FromResult(new TrimResult(process.ProcessId, true, 0, 0, null));
            engine.Settings.AutoOptimization = engine.Settings.IgnoreMemoryPressureThreshold = true;
            Assert.True(await runtime.RefreshSnapshotAsync());
            Assert.Equal(EngineRunResultCode.Completed, (await runtime.GlobalReclaimAsync()).Code);
            Assert.Empty(cleaner.Cleaned);
            Assert.Equal(0, cleaner.Reads);
        }
    });

    [Fact]
    public Task AutomaticSystemCleanRunsDueItemsOnceThenOnlyWaits() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => []);
        using (runtime)
        {
            var cleaner = new FakeCleaner();
            engine.SystemCleaner = cleaner;
            long registry = 54L << 20;
            engine.ReadCaptureTotalsForTest = () => new(0, 0, registry);
            engine.Settings.AutoOptimization = engine.Settings.IgnoreMemoryPressureThreshold = true;
            // The file-cache write-out is not available to automatic optimization even if the setting carries it.
            engine.Settings.SystemCleanEnabled = SystemCleanPolicy.All;
            Assert.True(await runtime.RefreshSnapshotAsync());
            Assert.Equal([SystemCleanItems.Registry, SystemCleanItems.FileCache, SystemCleanItems.CombinePages, SystemCleanItems.AllStandby], cleaner.Cleaned);
            Assert.False(runtime.IsBusy);
            registry -= 1 << 20;
            Assert.True(await runtime.RefreshSnapshotAsync());
            Assert.Equal(4, cleaner.Cleaned.Count);
            var status = engine.GetSystemCleanStatus(DateTimeOffset.UtcNow).ToDictionary(item => item.Item);
            Assert.Equal((1L << 20, SystemCleanDecision.CoolingDown), (status[SystemCleanItems.Registry].LastBytes!.Value, status[SystemCleanItems.Registry].Decision));
            Assert.Equal(SystemCleanDecision.CoolingDown, status[SystemCleanItems.FileCache].Decision);
            Assert.Equal(SystemCleanDecision.NothingToClean, status[SystemCleanItems.LowPriorityStandby].Decision);
            Assert.Equal(SystemCleanDecision.BelowThreshold, status[SystemCleanItems.ModifiedPages].Decision);
            Assert.Equal(SystemCleanDecision.OnGlobalReclaim, status[SystemCleanItems.ModifiedFileCache].Decision);
            Assert.Equal([300L << 20], status[SystemCleanItems.CombinePages].Recent);
            Assert.Equal(300L << 20, status[SystemCleanItems.CombinePages].DayBytes);
            engine.Settings.AutoOptimization = false;
            Assert.Equal(SystemCleanDecision.AutomaticOptimizationOff,
                engine.GetSystemCleanStatus(DateTimeOffset.UtcNow).Single(item => item.Item == SystemCleanItems.FileCache).Decision);
        }
    });

    [Fact]
    public Task GlobalReclaimCleansTickedItemsAfterTrimmingAndKeepsFiguresApart() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => [Process(false)]);
        using (runtime)
        {
            var cleaner = new FakeCleaner { Failing = SystemCleanItems.ModifiedFileCache };
            var cleanedAtTrim = new List<int>();
            engine.SystemCleaner = cleaner;
            engine.TrimProcessOverride = (process, _, _, _) =>
            {
                cleanedAtTrim.Add(cleaner.Cleaned.Count);
                return Task.FromResult(new TrimResult(process.ProcessId, true, 0, 0, null));
            };
            var statuses = new List<EngineEvent>();
            runtime.RunEvent += create => { if (create() is { Code: EngineEventKind.Status } status) statuses.Add(status); };
            engine.Settings.SystemCleanEnabled = SystemCleanItems.FileCache | SystemCleanItems.LowPriorityStandby | SystemCleanItems.ModifiedFileCache;
            Assert.Equal(EngineRunResultCode.Completed, (await runtime.GlobalReclaimAsync()).Code);
            Assert.Equal([SystemCleanItems.FileCache, SystemCleanItems.ModifiedFileCache], cleaner.Cleaned);
            Assert.Equal("GlobalReclaimSystemCleanFailedFormat", statuses[^1].Detail);
            Assert.Equal("300 MB", statuses[^1].Arguments![3].Text);
            Assert.Equal([0], cleanedAtTrim);
            // The manual button ignores the cooldown; the scheduled run does not.
            await runtime.GlobalReclaimAsync();
            Assert.Equal(4, cleaner.Cleaned.Count);
            engine.Settings.GlobalReclaimIntervalEnabled = true;
            engine.GlobalReclaimIntervalAnchor = DateTimeOffset.UtcNow.AddDays(-1);
            Assert.True(await runtime.RefreshSnapshotAsync());
            Assert.Equal(4, cleaner.Cleaned.Count);
            var status = engine.GetSystemCleanStatus(DateTimeOffset.UtcNow).ToDictionary(item => item.Item);
            Assert.True(status[SystemCleanItems.ModifiedFileCache].LastFailed);
            Assert.Equal(SystemCleanDecision.AutomaticOptimizationOff, status[SystemCleanItems.FileCache].Decision);
            Assert.Equal(SystemCleanDecision.Off, status[SystemCleanItems.Registry].Decision);
            Assert.Equal((2, 600L << 20), (status[SystemCleanItems.FileCache].DayCount, status[SystemCleanItems.FileCache].DayBytes));
        }
    });

    [Fact]
    public Task OptimizeNowCleansBeforeTrimmingButKeepsCostlyItemsWaiting() => OnOwnerThread(async context =>
    {
        var (engine, runtime) = Create(context, () => []);
        using (runtime)
        {
            var cleaner = new FakeCleaner();
            engine.SystemCleaner = cleaner;
            var statuses = new List<EngineEvent>();
            runtime.RunEvent += create => { if (create() is { Code: EngineEventKind.Status } status) statuses.Add(status); };
            engine.Settings.SystemCleanEnabled = SystemCleanPolicy.All;
            await runtime.OptimizeAsync(new());
            // 100 MB of modified pages is under their bar; the file-cache write-out belongs to global reclaim.
            Assert.Equal([SystemCleanItems.Registry, SystemCleanItems.FileCache, SystemCleanItems.CombinePages, SystemCleanItems.AllStandby], cleaner.Cleaned);
            Assert.Equal("OptimizationSystemCleanFormat", statuses[^1].Detail);
            await runtime.OptimizeAsync(new());
            // Pressed again: the light items run, the standby purge is still cooling down.
            Assert.Equal([SystemCleanItems.Registry, SystemCleanItems.FileCache, SystemCleanItems.CombinePages], cleaner.Cleaned.Skip(4));
            // Optimizing one program leaves the system alone.
            await runtime.OptimizeAsync(new(new OptimizationTargetIdentity("gone", "gone")));
            Assert.Equal(7, cleaner.Cleaned.Count);
            Assert.False(runtime.IsBusy);
        }
    });

    [Fact]
    public void OnlyANewInstallationStartsWithTheSuggestedItems()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-first-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var first = new EngineHost("test", directory);
            first.ApplyFirstRunDefaults();
            Assert.Equal(SystemCleanPolicy.Recommended, first.Settings.SystemCleanEnabled);
            // Settings written by a version without the feature: nothing is turned on for the user.
            File.WriteAllText(Path.Combine(directory, "settings.json"), $$"""{"SettingsVersion":{{SettingsSchema.CurrentVersion}},"AutoOptimization":true}""");
            var existing = new EngineHost("test", directory);
            existing.ApplyFirstRunDefaults();
            Assert.True(existing.Settings.AutoOptimization);
            Assert.Equal(SystemCleanItems.None, existing.Settings.SystemCleanEnabled);
            Assert.Equal(SystemCleanRules.Default, existing.Settings.SystemCleanRules);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void PartialAndExtremeCleanRulesAreRepairedOnLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"museram-rules-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, $$$"""{"SettingsVersion":{{{SettingsSchema.CurrentVersion}}},"SystemCleanRules":{"FileCacheMinutes":0,"RegistryMinutes":120}}""");
            var store = new LocalSettingsStore(path);
            var settings = store.Load();
            Assert.Equal(SystemCleanRules.Default with { FileCacheMinutes = 1, RegistryMinutes = 120 }, settings.SystemCleanRules);
            store.Save(settings);
            Assert.Equal(settings.SystemCleanRules, store.Load().SystemCleanRules);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SystemCleanRecordsSurviveARestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var now = DateTimeOffset.UtcNow;
        var records = new[] { new SystemCleanHistory(SystemCleanItems.Registry).Ran(now, true, 1 << 20),
            new SystemCleanHistory(SystemCleanItems.FileCache).Ran(now, true, 5) with { RetainedBytes = 3 } };
        new SystemCleanStore(directory).Save(records);
        var loaded = new SystemCleanStore(directory).Load();
        Assert.Equal([1 << 20], loaded[0].Recent!);
        Assert.Equal(records, loaded.Select((record, index) => record with { Recent = records[index].Recent }));
        var status = new EngineHost("test", directory) { SystemCleaner = new FakeCleaner() }.GetSystemCleanStatus(now);
        Assert.NotNull(status.Single(item => item.Item == SystemCleanItems.Registry).CooldownEnd);
        Directory.Delete(directory, true);
    }

    private static ProcessSnapshot Process(bool foreground) => new(424242, "app", @"C:\Apps\app.exe", null,
        512L * 1024 * 1024, 0, 0, foreground, false, true, 90, 133_000_000_000_424_242);

    private static (EngineHost, EngineRuntime) Create(OwnerContext context, Func<IReadOnlyList<ProcessSnapshot>> capture)
    {
        var directory = Path.Combine(Path.GetTempPath(), "museram-b3a-" + Guid.NewGuid().ToString("N"));
        var engine = new EngineHost("test", directory, capture);
        engine.Settings.DiagnosticDataCollectionEnabled = false;
        engine.Settings.IntelligentCandidateSelection = false;
        engine.Settings.RuntimeProgressPersistenceEnabled = false;
        engine.Settings.AutoOptimization = false;
        engine.Settings.ScheduledOptimizationEnabled = false;
        engine.Settings.GlobalReclaimIntervalEnabled = false;
        engine.Settings.GlobalReclaimStartupDelayEnabled = false;
        engine.Settings.LongIdleOptimizationEnabled = false;
        engine.Settings.EnhancedSafety = false;
        var runtime = new EngineRuntime(engine, context);
        return (engine, runtime);
    }

    private sealed class ObservationHooks : IEngineObservationHooks
    {
        public void AfterRuleStatesObserved() { }
        public void AfterReboundHistoryObserved() { }
        public void AfterBenefitLearningObserved() { }
        public void AfterLongTermRetryPermissionsUpdated(MemorySnapshot memory) { }
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Learning disabled");
        public TimeSpan CurrentSessionUptime() => throw new InvalidOperationException("Runtime owns clock");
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

}
