using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class SettingsProtocolTests
{
    private static EngineHost Host() => new("test", Path.Combine(Path.GetTempPath(), "museram-b4a-" + Guid.NewGuid().ToString("N")), () => []);
    private static EngineRuntime Runtime(EngineHost host) => new(host, SynchronizationContext.Current ?? new SynchronizationContext(), new Hooks());
    private static UpdateSettingsCommand Command(EngineHost host, Action<LocalSettings> mutate, params SettingsEffect[] effects)
    {
        var before = host.Settings.DeepClone();
        var after = before.DeepClone();
        mutate(after);
        return new(host.SettingsRevision, SettingsMergePatch.Create(before, after), effects);
    }
    private static string Json(LocalSettings settings) => JsonSerializer.Serialize(settings, EngineJsonContext.Default.LocalSettings);

    [Fact]
    public void RepresentativeMutationsMatchEverySerializedField()
    {
        Action<LocalSettings>[] mutations =
        [
            settings => settings.AutoOptimization = true,
            settings => settings.WindowWidth = null,
            settings => settings.ActiveCustomProfileId = null,
            settings => settings.CustomStableStateSuppression = settings.CustomStableStateSuppression with { MinimumSamples = 17 },
            settings => settings.ProtectedPaths = [@"C:\apps\one.exe", @"C:\apps\two.exe"],
            settings => ApplicationProtectionSettings.ProtectEntireFamily(settings, @"C:\apps\one.exe"),
            settings => ApplicationProtectionSettings.Replace(settings, []),
            settings => settings.ApplicationProtectionRules = null,
            settings => settings.CustomProfiles.Add(CustomProfilePolicy.Create(OptimizationProfile.Turbo, "方案 café", 0)),
            settings => { settings.CustomProfiles[0].Name = "改名"; settings.CustomProfiles[0].Settings = settings.CustomProfiles[0].Settings with { IgnoreMemoryPressureThreshold = true }; },
            settings => settings.CustomProfiles.Clear(),
            settings => settings.StableAnchorSettings.Add(new("scope", "family", StableAnchorMode.Fixed, 123)),
            settings => settings.ApplicationOptimizationRules = [new() { Id = "rule", Targets = [new() { Path = @"C:\apps\one.exe" }] }]
        ];
        foreach (var mutate in mutations)
        {
            var before = new LocalSettings { WindowWidth = 900, ActiveCustomProfileId = "custom", ApplicationProtectionRules = [],
                CustomProfiles = [CustomProfilePolicy.Create(OptimizationProfile.Turbo, "原方案", 0)] };
            var expected = before.DeepClone();
            mutate(expected);
            var patch = SettingsMergePatch.Create(before, expected);
            var actual = SettingsMergePatch.Apply(before, patch);
            Assert.Equal(Json(expected), Json(actual));
            Assert.Equal(900, before.WindowWidth);
        }
    }

    [Fact]
    public void PatchContainsOnlyChangedMembersAndReplacesArrays()
    {
        var before = new LocalSettings { WindowWidth = 900 };
        var after = before.DeepClone();
        after.AutoOptimization = true;
        Assert.Single(SettingsMergePatch.Create(before, after));
        after.WindowWidth = null;
        Assert.Null(SettingsMergePatch.Create(before, after)["WindowWidth"]);
        after.ProtectedPaths.Add("one");
        Assert.IsType<JsonArray>(SettingsMergePatch.Create(before, after)["ProtectedPaths"]);
        after.CustomStableStateSuppression = after.CustomStableStateSuppression with { MinimumSamples = 19 };
        Assert.Single(SettingsMergePatch.Create(before, after)["CustomStableStateSuppression"]!.AsObject());
    }

    [Fact]
    public void OldBasePatchPreservesInterveningEngineWrites()
    {
        var host = Host();
        using var runtime = Runtime(host);
        host.Settings.DiagnosticDataCollectionEnabled = true;
        var patch = Command(host, settings => settings.LightTheme = false);
        Assert.True(host.TryUpdateSettings(settings => settings.LastAutomaticUpdateCheckUtc = DateTimeOffset.UnixEpoch).Succeeded);
        var result = host.UpdateSettings(patch, runtime);
        Assert.Equal(SettingsResultCode.Success, result.Code);
        Assert.True(result.AppliedToNewerRevision);
        Assert.Equal(DateTimeOffset.UnixEpoch, host.Settings.LastAutomaticUpdateCheckUtc);
        Assert.False(host.Settings.LightTheme);
        Assert.Equal(2, result.Revision);
        Assert.Contains("applying changed fields to current settings.", File.ReadAllText(host.DiagnosticLog.LogFile));
        result.Settings!.ProtectedPaths.Add("client-only");
        Assert.Empty(host.Settings.ProtectedPaths);
    }

    [Fact]
    public void PersistenceFailurePreservesSettingsRevisionAndErrorLog()
    {
        var host = Host();
        host.Settings.DiagnosticDataCollectionEnabled = true;
        host.PersistSettingsOverride = _ => throw new IOException("disk full");
        using var runtime = Runtime(host);
        var before = host.Settings;
        var result = host.UpdateSettings(Command(host, settings => settings.AutoOptimization = true,
            new SettingsEffect(SettingsEffectKind.ResetScheduledOptimizationAnchor)), runtime);
        Assert.Equal(SettingsResultCode.PersistenceFailed, result.Code);
        Assert.Equal("disk full", result.Error);
        Assert.Equal(0, result.Revision);
        Assert.Same(before, host.Settings);
        Assert.False(host.SettingsWriteAvailable);
        Assert.Contains("Unable to save settings.", File.ReadAllText(host.DiagnosticLog.LogFile));
    }

    public static IEnumerable<object[]> Effects() => Enum.GetValues<SettingsEffectKind>().Select(kind => new object[] { kind });

    [Theory]
    [MemberData(nameof(Effects))]
    public void NamedEffectRunsOnlyAfterPersistence(SettingsEffectKind kind)
    {
        foreach (var fail in new[] { false, true })
        {
            var limiter = new FakeLimiter();
            var host = new EngineHost("test", Path.Combine(Path.GetTempPath(), "museram-b4a-" + Guid.NewGuid().ToString("N")), limiter);
            host.PersistSettingsOverride = _ => { if (fail) throw new IOException("disk"); };
            using var runtime = Runtime(host);
            var old = DateTimeOffset.UtcNow.AddDays(-1);
            host.ScheduledOptimizationAnchor = old;
            host.GlobalReclaimIntervalAnchor = old;
            host.LastSuccessfulOptimizationAt = old;
            host.LastLongIdleEvaluationAt = old;
            host.GlobalReclaimStartupDelayCompleted = false;
            host.LastLargeMemoryOpportunityAt = old;
            host.PendingRuntimeActivities.Add(new("family", 1, 2, 3, 4, 5));
            var target = new ApplicationOptimizationRuleTarget { Path = @"C:\apps\one.exe" };
            var rule = new ApplicationOptimizationRule { Id = "rule", Targets = [target] };
            host.ApplicationRuleStates["rule"] = new();
            var state = host.ApplicationRuleRuntime.GetTargetState(rule, target);

            var process = new ProcessSnapshot(42, "app", @"C:\apps\one.exe", null, 300L * 1024 * 1024, 0, 0, false, false, true, 90, 133000000000000000);
            var candidate = new MemoryCapCandidate("component", "App", process, 100L * 1024 * 1024);
            var now = DateTimeOffset.UtcNow;
            host.MemoryCaps.Update([process], [candidate], true, now);
            host.MemoryCaps.Update([process], [candidate], true, now.AddMinutes(3));
            Assert.Single(host.MemoryCaps.CappedProcesses);
            var effect = new SettingsEffect(kind, "rule", rule, target);
            var result = host.UpdateSettings(Command(host, settings => settings.AutoOptimization = true, effect), runtime);
            Assert.Equal(fail ? SettingsResultCode.PersistenceFailed : SettingsResultCode.Success, result.Code);
            switch (kind)
            {
                case SettingsEffectKind.ResetScheduledOptimizationAnchor: Assert.Equal(fail, host.ScheduledOptimizationAnchor == old); break;
                case SettingsEffectKind.ResetGlobalReclaimIntervalAnchor: Assert.Equal(fail, host.GlobalReclaimIntervalAnchor == old); break;
                case SettingsEffectKind.RecomputeGlobalReclaimStartupDelay: Assert.Equal(!fail, host.GlobalReclaimStartupDelayCompleted); break;
                case SettingsEffectKind.ResetLongIdleEvaluation:
                    Assert.Equal(fail, host.LastSuccessfulOptimizationAt == old);
                    Assert.Equal(fail, host.LastLongIdleEvaluationAt == old); break;
                case SettingsEffectKind.ResetRuleExecution:
                    Assert.Equal(fail, host.ApplicationRuleStates.ContainsKey("rule"));
                    if (fail) Assert.Same(state, host.ApplicationRuleRuntime.GetTargetState(rule, target));
                    else Assert.NotSame(state, host.ApplicationRuleRuntime.GetTargetState(rule, target)); break;
                case SettingsEffectKind.ResetRuleTargetExecution:
                    if (fail) Assert.Same(state, host.ApplicationRuleRuntime.GetTargetState(rule, target));
                    else Assert.NotSame(state, host.ApplicationRuleRuntime.GetTargetState(rule, target)); break;
                case SettingsEffectKind.UpdateMonitoringInterval: Assert.Equal(!fail, runtime.MonitoringInterval != MonitoringIntervalPolicy.IdleInterval); break;
                case SettingsEffectKind.DiagnosticCollectionChanged:
                    Assert.Equal(fail ? 0 : 1, host.CalibrationWriteGeneration);
                    Assert.Equal(fail, host.LastLargeMemoryOpportunityAt == old); break;
                case SettingsEffectKind.RuntimeProgressPersistenceChanged: Assert.Equal(fail ? 1 : 0, host.PendingRuntimeActivities.Count); break;
                case SettingsEffectKind.LiftBackgroundMemoryCaps:
                    Assert.Equal(fail ? 1 : 0, host.MemoryCaps.CappedProcesses.Count);
                    Assert.Equal(fail ? 0 : 1, limiter.Lifts); break;
            }
        }
    }

    [Theory]
    [InlineData("registration", SettingsResultCode.RegistrationFailed)]
    [InlineData("persistence", SettingsResultCode.PersistenceFailed)]
    [InlineData("compensation", SettingsResultCode.CompensationFailed)]
    [InlineData("success", SettingsResultCode.Success)]
    public void StartupCommandUsesTransactionAndNeverRealRegistration(string failure, SettingsResultCode expected)
    {
        var host = Host();
        var registered = false;
        host.ApplyStartupPreference = enabled =>
        {
            if (failure == "registration" && enabled || failure == "compensation" && !enabled) throw new IOException("registration");
            registered = enabled;
        };
        host.ReadStartupPreference = () => registered;
        host.PersistSettingsOverride = _ => { if (failure is "persistence" or "compensation") throw new IOException("persist"); };
        var result = host.SetStartWithWindows(true);
        Assert.Equal(expected, result.Code);
        Assert.Equal(expected == SettingsResultCode.Success, host.Settings.StartWithWindows);
        Assert.Equal(expected == SettingsResultCode.Success ? 1 : 0, result.Revision);
        Assert.Equal(failure is "success" or "compensation", registered);
        if (expected != SettingsResultCode.Success) Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ReplaceImportAndRestorePreserveLocalFieldsAndFailAtomically(bool import, bool fail)
    {
        var host = Host();
        using var runtime = Runtime(host);
        host.Settings.WindowWidth = 777;
        host.PersistSettingsOverride = _ => { if (fail) throw new IOException("disk"); };
        var replacement = host.Settings.DeepClone();
        replacement.AutoOptimization = true;
        replacement.WindowWidth = 1234;
        string? backup = null;
        if (import)
        {
            backup = ConfigBackups.Create(Path.GetDirectoryName(host.SettingsStore.SettingsFile)!, "{}", DateTimeOffset.UtcNow, "import");
        }
        var result = host.ReplaceSettings(new(replacement, backup), runtime);
        Assert.Equal(fail ? SettingsResultCode.PersistenceFailed : SettingsResultCode.Success, result.Code);
        Assert.Equal(!fail, host.Settings.AutoOptimization);
        Assert.Equal(777, host.Settings.WindowWidth);
        Assert.Equal(fail ? 0 : 1, result.Revision);
        if (import) Assert.Equal(backup, ConfigBackups.GetRestorePoint(Path.GetDirectoryName(host.SettingsStore.SettingsFile)!));
    }

    [Fact]
    public Task ClientSerializesUpdatesStartupAndReplacementAndOwnsDecodedCopies() => OnOwnerThread(async context =>
    {
        var host = Host();
        var writes = new List<string>();
        host.PersistSettingsOverride = settings => writes.Add(settings.LanguageCode);
        var registered = false;
        host.ApplyStartupPreference = enabled => registered = enabled;
        host.ReadStartupPreference = () => registered;
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        var received = client.LatestSnapshot!.Settings;
        received.CustomProfiles.Add(CustomProfilePolicy.Create(OptimizationProfile.Turbo, "UI", 0));
        Assert.Empty(host.Settings.CustomProfiles);
        var first = client.UpdateSettingsAsync(settings => { settings.LanguageCode = "en"; settings.ProtectedPaths.Add("one"); });
        var second = client.UpdateSettingsAsync(settings => { settings.LanguageCode = "zh-CN"; settings.ProtectedPaths.Add("two"); });
        var startup = client.SetStartWithWindowsAsync(true);
        var responses = await Task.WhenAll(first, second, startup);
        Assert.All(responses, response => Assert.Equal(SettingsResultCode.Success, response.SettingsResult!.Code));
        Assert.Equal(new[] { "en", "zh-CN", "zh-CN" }, writes);
        Assert.Equal(new[] { "one", "two" }, host.Settings.ProtectedPaths);
        Assert.True(host.Settings.StartWithWindows);
        Assert.Equal(3, client.LatestSnapshot!.SettingsRevision);
        Assert.Equal(context.OwnerThread, Environment.CurrentManagedThreadId);
        Assert.False(client.HasPendingSettingsCommands);
    });

    [Fact]
    public void WindowSettingsViewRejectsOlderAndSameRevisionAndCopiesNestedObjects()
    {
        var host = Host();
        var view = new SettingsView();
        var snapshot = host.Settings.DeepClone();
        snapshot.CustomProfiles.Add(CustomProfilePolicy.Create(OptimizationProfile.Turbo, "original", 0));
        view.Accept(4, snapshot);
        view.Settings.CustomProfiles[0].Name = "UI edit";
        view.Settings.ProtectedPaths.Add("UI path");
        Assert.Equal("original", snapshot.CustomProfiles[0].Name);
        Assert.Empty(host.Settings.ProtectedPaths);
        view.Accept(3, new() { LanguageCode = "old" });
        view.Accept(4, new() { LanguageCode = "same" });
        Assert.NotEqual("old", view.Settings.LanguageCode);
        Assert.NotEqual("same", view.Settings.LanguageCode);
        view.Accept(5, new() { LanguageCode = "en" });
        Assert.Equal("en", view.Settings.LanguageCode);
        Assert.Equal(5, view.Revision);
    }

    [Fact]
    public void SettingsCommandsAndEveryEffectCrossTheRealCodec()
    {
        foreach (var kind in Enum.GetValues<SettingsEffectKind>())
        {
            var request = new EngineMessage { Kind = EngineMessageKind.Request, RequestId = 13,
                Request = new(EngineRequestKind.UpdateSettings, SettingsUpdate: new(8,
                    new JsonObject { ["WindowWidth"] = null, ["ProtectedPaths"] = new JsonArray("one", "two") },
                    [new(kind, "rule", new() { Id = "rule" }, new() { Path = @"C:\apps\one.exe" })])) };
            var decoded = EngineMessageCodec.Decode(EngineMessageCodec.Encode(request), out _);
            Assert.Equal(EngineDecodeStatus.Success, decoded.Status);
            Assert.Equal(kind, decoded.Message!.Request!.SettingsUpdate!.Effects[0].Kind);
            Assert.NotSame(request.Request!.SettingsUpdate!.Patch, decoded.Message.Request.SettingsUpdate.Patch);
        }
        var replacement = new EngineMessage { Kind = EngineMessageKind.Request, RequestId = 14,
            Request = new(EngineRequestKind.ReplaceSettings, SettingsReplacement: new(new(), "backup")) };
        Assert.Equal("backup", EngineMessageCodec.Decode(EngineMessageCodec.Encode(replacement), out _).Message!.Request!.SettingsReplacement!.ImportBackupPath);
    }

    [Fact]
    public Task QueueSurvivesFailureAndQuickReverseRequests() => OnOwnerThread(async context =>
    {
        var host = Host();
        var attempts = 0;
        host.PersistSettingsOverride = _ => { if (++attempts == 1) throw new IOException("first fails"); };
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        var first = client.UpdateSettingsAsync(settings => settings.TrayClickOpensMainWindow = true);
        var second = client.UpdateSettingsAsync(settings => settings.TrayClickOpensMainWindow = false);
        Assert.True(client.HasPendingSettingsCommands);
        Assert.Equal(SettingsResultCode.PersistenceFailed, (await first).SettingsResult!.Code);
        Assert.Equal(SettingsResultCode.Success, (await second).SettingsResult!.Code);
        Assert.False(host.Settings.TrayClickOpensMainWindow);
        Assert.Equal(1, host.SettingsRevision);
        Assert.True(client.LatestSnapshot!.SettingsWriteAvailable);
        var replacement = host.Settings.DeepClone();
        replacement.ColorTheme = "Green";
        Assert.Equal(SettingsResultCode.Success, (await client.ReplaceSettingsAsync(replacement)).SettingsResult!.Code);
        Assert.Equal("Green", host.Settings.ColorTheme);
    });

    [Fact]
    public void RealStoreRoundTripUsesExistingFormatAndSuccessSnapshotsFollowEffects()
    {
        var host = Host();
        using var runtime = Runtime(host);
        var old = host.ScheduledOptimizationAnchor;
        var publications = new List<(long Revision, DateTimeOffset Anchor)>();
        host.CoreSnapshotChanged += _ => publications.Add((host.SettingsRevision, host.ScheduledOptimizationAnchor));
        var result = host.UpdateSettings(Command(host, settings =>
        {
            settings.AutoOptimization = true;
            settings.CustomProfiles.Add(CustomProfilePolicy.Create(OptimizationProfile.Turbo, "测试", 0));
            ApplicationProtectionSettings.ProtectEntireFamily(settings, @"C:\apps\one.exe");
        }, new SettingsEffect(SettingsEffectKind.ResetScheduledOptimizationAnchor)), runtime);
        Assert.Equal(SettingsResultCode.Success, result.Code);
        var disk = new LocalSettingsStore(host.SettingsStore.SettingsFile).LoadWithStatus();
        Assert.Null(disk.ErrorMessage);
        Assert.Equal(Json(host.Settings), Json(disk.Settings));
        var publication = Assert.Single(publications);
        Assert.Equal(1, publication.Revision);
        Assert.Equal(host.ScheduledOptimizationAnchor, publication.Anchor);
        Assert.NotEqual(old, publication.Anchor);
    }

    [Fact]
    public Task SettingsContinuationCanReadCommittedValueBeforeRequestingOptimization() => OnOwnerThread(async context =>
    {
        var host = Host();
        host.PersistSettingsOverride = _ => { };
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        var response = await client.UpdateSettingsAsync(settings => settings.QuickCandidateSelection = true);
        Assert.True(response.SettingsResult!.Settings!.QuickCandidateSelection);
        Assert.True(client.LatestSnapshot!.Settings.QuickCandidateSelection);
        Assert.True(host.Settings.QuickCandidateSelection);
        Assert.Equal(EngineResponseStatus.Success, (await client.RefreshPreviewAsync()).Status);
        Assert.True(host.Settings.QuickCandidateSelection);
    });

    [Fact]
    public Task FailureReplyKeepsRevisionAndCarriesErrorAcrossCodec() => OnOwnerThread(async context =>
    {
        var host = Host();
        host.Settings.DiagnosticDataCollectionEnabled = true;
        host.PersistSettingsOverride = _ => throw new IOException("read-only");
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        var response = await client.UpdateSettingsAsync(settings => settings.AutoOptimization = true,
            new SettingsEffect(SettingsEffectKind.ResetLongIdleEvaluation));
        Assert.Equal("read-only", response.SettingsResult!.Error);
        Assert.Equal(0, response.SettingsResult.Revision);
        Assert.False(client.LatestSnapshot!.SettingsWriteAvailable);
        Assert.False(client.LatestSnapshot.Settings.AutoOptimization);
        Assert.Contains("Unable to save settings.", File.ReadAllText(host.DiagnosticLog.LogFile));
        Assert.NotNull((await client.GetLongIdleStatusAsync()).LongIdleStatus);
    });

    [Fact]
    public Task RapidOppositeWritesCommitInSendingOrder() => OnOwnerThread(async context =>
    {
        var host = Host();
        var states = new List<bool>();
        host.PersistSettingsOverride = settings => states.Add(settings.TrayClickOpensMainWindow);
        using var runtime = new EngineRuntime(host, context, new Hooks());
        using var channel = new LoopbackEngineChannel(context);
        using var server = new EngineProtocolServer(host, runtime, channel);
        using var client = new EngineClient(channel, context);
        client.Connect();
        await client.GetCoreSnapshotAsync();
        var first = client.UpdateSettingsAsync(settings => settings.TrayClickOpensMainWindow = true);
        var second = client.UpdateSettingsAsync(settings => settings.TrayClickOpensMainWindow = false);
        await Task.WhenAll(first, second);
        Assert.Equal(new[] { true, false }, states);
        Assert.False(host.Settings.TrayClickOpensMainWindow);
        Assert.Equal(2, host.SettingsRevision);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RuntimeProgressTogglePersistsOrClearsOnlyAfterSettingsCommit(bool enabled)
    {
        var host = Host();
        using var runtime = Runtime(host);
        runtime.RestoredSessionUptime = TimeSpan.FromHours(2);
        var result = host.UpdateSettings(Command(host, settings => settings.RuntimeProgressPersistenceEnabled = enabled,
            new SettingsEffect(SettingsEffectKind.RuntimeProgressPersistenceChanged)), runtime);
        Assert.Equal(SettingsResultCode.Success, result.Code);
        Assert.Equal(enabled, File.Exists(host.RuntimeProgressStore.ProgressFile));
        Assert.Equal(enabled ? TimeSpan.FromHours(2) : TimeSpan.Zero, runtime.RestoredSessionUptime);
    }

    [Fact]
    public void InvalidImportRecoveryPathDoesNotCommitOrResetRuntime()
    {
        var host = Host();
        using var runtime = Runtime(host);
        var before = host.Settings;
        var anchor = host.ScheduledOptimizationAnchor;
        var replacement = before.DeepClone();
        replacement.AutoOptimization = true;
        var result = host.ReplaceSettings(new(replacement, "missing-backup.json"), runtime);
        Assert.Equal(SettingsResultCode.PersistenceFailed, result.Code);
        Assert.Same(before, host.Settings);
        Assert.Equal(anchor, host.ScheduledOptimizationAnchor);
        Assert.Equal(0, host.SettingsRevision);
    }

    private sealed class FakeLimiter : IWorkingSetLimiter
    {
        public int Lifts;
        public bool TryApply(int pid, long start, long maximum) => true;
        public bool TryLift(int pid, long start, long headroom) { Lifts++; return true; }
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
        public bool TryUpdateSettings(Action<LocalSettings> mutate) => throw new InvalidOperationException("Engine owns persistence.");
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
