using System.Text;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

public sealed class EngineRoleAndTransferTests(ITestOutputHelper output)
{
    [Fact]
    public void EngineOwnsNativeWiringAndRemovesHookBetweenShutdownAndSave()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        var steps = new List<string>();
        var native = new Events(steps);
        using var role = new EngineHostRole(fixture.Host, fixture.Context, systemEvents: native);
        role.LifecycleStep = steps.Add;
        role.PrepareStage(EngineStartupStage.Subsystems);
        role.PrepareStage(EngineStartupStage.Subsystems);
        Assert.Equal(new[] { "LiftCapsLeftByPreviousRun", "InstallForeground", "ResumeFreezesLeftByPreviousRun", "SubscribeSessionEnding", "PruneHealth" }, steps);
        Assert.NotNull(native.Foreground);
        Assert.NotNull(native.Ending);
        native.Foreground!(0);
        native.Ending!();
        fixture.Context.Wait(role.CloseAsync());
        Assert.Equal(new[] { "DrainRefreshAsync", "BeginShutdown", "RemoveForeground", "SaveShutdownState", "StopMonitoring", "CompleteShutdown" }, steps.Skip(5));
        role.Dispose();
        Assert.Equal("DisposeEvents", steps.Last());
        Assert.DoesNotContain(typeof(EngineHost).Assembly.GetReferencedAssemblies(), reference => reference.Name is "PresentationFramework" or "PresentationCore" or "WindowsBase" or "System.Windows.Forms");
    }

    [Fact]
    public void ConfigCommandsMatchOriginalBytesAndBindRestoreBeforeCommit()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var now = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        var expectedDirectory = Path.Combine(fixture.Directory, "expected");
        Directory.CreateDirectory(expectedDirectory);
        ConfigTransferResult Send(ConfigTransferCommand command) => fixture.Context.Wait(client.TransferConfigurationAsync(command));
        var state = new SyncState
        {
            DeviceId = "e275a143-c36d-45fe-9fbb-1c6e33d0557b",
            Items = new() { ["field"] = new("hash", now, "device", false) }
        };
        Assert.True(SyncStateStore.Save(expectedDirectory, state));
        Assert.True(Send(new(ConfigTransferAction.SaveState, State: state)).Success);
        Assert.Equal(File.ReadAllBytes(Path.Combine(expectedDirectory, "sync-state.json")), File.ReadAllBytes(Path.Combine(fixture.Directory, "sync-state.json")));
        var loaded = Send(new(ConfigTransferAction.LoadState)).State!;
        Assert.Equal(state.DeviceId, loaded.DeviceId);
        Assert.Equal(state.Items["field"], loaded.Items["field"]);
        Assert.NotSame(state, loaded);
        var original = ConfigSettingsTransfer.Serialize(fixture.Host.Settings, expectedDirectory);
        var backup = Send(new(ConfigTransferAction.CreateBackup, At: now));
        Assert.True(backup.Success, backup.Error);
        var expectedBackup = ConfigBackups.Create(expectedDirectory, original, now, "import");
        Assert.Equal(File.ReadAllBytes(expectedBackup), File.ReadAllBytes(backup.Path!));
        var listed = Assert.Single(Send(new(ConfigTransferAction.ListBackups)).Backups!);
        Assert.Equal(backup.Path, listed.Path);
        Assert.Equal(now, listed.CreatedAtUtc);
        Assert.Equal("import", listed.Reason);
        Assert.Equal(original, Send(new(ConfigTransferAction.ReadBackup, BackupPath: listed.Path)).Contents);
        Assert.False(Send(new(ConfigTransferAction.ReadBackup, BackupPath: Path.Combine(expectedDirectory, "sync-state.json"))).Success);
        var invalid = Send(new(ConfigTransferAction.ReadBackup, BackupPath: "not-a-backup"));
        Assert.False(invalid.Success);
        Assert.Equal(nameof(InvalidOperationException), invalid.ErrorType);
        Assert.Null(Send(new(ConfigTransferAction.GetRestorePoint)).Path);
        var replacement = client.CurrentSettings.DeepClone();
        replacement.LanguageCode = "en";
        Assert.Equal(SettingsResultCode.Success, fixture.Context.Wait(client.ReplaceSettingsAsync(replacement, listed.Path)).SettingsResult!.Code);
        AtomicSyncFile.Write(Path.Combine(expectedDirectory, "backups", "last-import.json"), System.Text.Json.JsonSerializer.Serialize(Path.GetFileName(listed.Path)));
        Assert.Equal(File.ReadAllBytes(Path.Combine(expectedDirectory, "backups", "last-import.json")), File.ReadAllBytes(Path.Combine(fixture.Directory, "backups", "last-import.json")));
        Assert.Equal(listed.Path, Send(new(ConfigTransferAction.GetRestorePoint)).Path);
        Assert.True(Send(new(ConfigTransferAction.ClearRestorePoint)).Success);
        ConfigBackups.ClearRestorePoint(expectedDirectory);
        Assert.Equal(File.ReadAllBytes(Path.Combine(expectedDirectory, "backups", "last-import.json")), File.ReadAllBytes(Path.Combine(fixture.Directory, "backups", "last-import.json")));
        Assert.Null(Send(new(ConfigTransferAction.GetRestorePoint)).Path);
        Assert.Equal(fixture.Directory, Send(new(ConfigTransferAction.EnsureDataDirectory)).Path);
    }

    [Fact]
    public void HealthFrameBudgetIsMeasuredAndRoundTripsIndependentHours()
    {
        var hours = EnginePipeTests.CreateHealthHours();
        var message = new EngineMessage { Kind = EngineMessageKind.Response, RequestId = 1,
            Response = new(EngineResponseStatus.Success, HealthHours: hours) };
        var bytes = EngineMessageCodec.Encode(message);
        output.WriteLine($"168h x 200 apps with unique 256-char names: {bytes.Length} framed bytes; maximum payload {EngineMessageCodec.MaximumPayloadBytes}.");
        Assert.InRange(bytes.Length, 1024 * 1024, EngineMessageCodec.MaximumPayloadBytes / 2);
        var decoded = EngineMessageCodec.Decode(bytes, out var consumed);
        Assert.Equal(EngineDecodeStatus.Success, decoded.Status);
        Assert.Equal(bytes.Length, consumed);
        Assert.Equal(hours[167].Apps[199], decoded.Message!.Response!.HealthHours![167].Apps[199]);
        Assert.NotSame(hours, decoded.Message.Response.HealthHours);
    }

    [Fact]
    public void HiddenTrafficUsesActualCodecAndRecordsRoundTripBytes()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var channel = new LoopbackEngineChannel(fixture.Context);
        using var server = new EngineProtocolServer(fixture.Host, fixture.Role.Runtime, channel);
        using var client = new EngineClient(channel, fixture.Context);
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var frames = new List<(EngineMessage Message, int Bytes)>();
        channel.ClientFrameEncoded += (message, bytes) => frames.Add((message, bytes));
        var at = DateTimeOffset.Parse("2026-12-07T00:00:00Z");
        var memory = new MemorySnapshot(16UL << 30, 8UL << 30, 50);
        var cases = new (string Name, EngineRequest Request, Func<Task<EngineResponse>> Send)[]
        {
            ("SampleMemory", new(EngineRequestKind.SampleMemory), client.SampleMemoryAsync),
            ("ObserveReboundRate", new(EngineRequestKind.ObserveReboundRate, ReboundRate: new(memory, at)), () => client.ObserveReboundRateAsync(memory, at)),
            ("GetLongIdleStatus", new(EngineRequestKind.GetLongIdleStatus), client.GetLongIdleStatusAsync),
            ("GetHealthHours", new(EngineRequestKind.GetHealthHours, QueryTime: at), () => client.GetHealthHoursAsync(at)),
            ("GetLearning", new(EngineRequestKind.GetLearning), () => client.GetLearningAsync()),
            ("GetRuleStates", new(EngineRequestKind.GetRuleStates), () => client.GetRuleStatesAsync()),
            ("GetReboundData", new(EngineRequestKind.GetReboundData, QueryTime: at), () => client.GetReboundDataAsync(at)),
            ("GetActivityHistory", new(EngineRequestKind.GetActivityHistory), client.GetActivityHistoryAsync),
            ("RefreshObservation", new(EngineRequestKind.RefreshObservation, WaitForRefresh: false), () => client.RefreshObservationAsync(false)),
        };
        foreach (var item in cases)
        {
            frames.Clear();
            fixture.Context.Wait(item.Send());
            var requestBytes = EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Request, RequestId = 1, Request = item.Request }).Length;
            output.WriteLine($"{item.Name}: request {requestBytes}; responses/events {frames.Sum(frame => frame.Bytes)}; frames {frames.Count}.");
            Assert.NotEmpty(frames);
        }
        foreach (var request in new EngineRequest[]
        {
            new(EngineRequestKind.WriteUiLog, UiLog: new(UiLogLevel.Info, "Self trim after hiding: sample")),
            new(EngineRequestKind.RecordUiCalibration, UiCalibration: new(Stall: new(at, "build", "UI", 300, false, null))),
            new(EngineRequestKind.SetWindowVisible, WindowVisible: false),
            new(EngineRequestKind.SetHealthWindowVisible, HealthWindowVisible: false),
            new(EngineRequestKind.SetProcessSubscription, ProcessSubscription: new()),
        })
        {
            // Use the same request envelope and real server; no artificial query barrier.
            frames.Clear();
            var requestBytes = EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Request, RequestId = 1, Request = request }).Length;
            channel.SendToHost(new() { Kind = EngineMessageKind.Request, RequestId = 1, Request = request });
            fixture.Context.Drain();
            output.WriteLine($"{request.Command}: request {requestBytes}; responses/events {frames.Sum(frame => frame.Bytes)}; frames {frames.Count}.");
            Assert.NotEmpty(frames);
        }
    }

    [Fact]
    public void RecentWarningsReachTheInterfaceForAProblemReport()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var channel = new LoopbackEngineChannel(fixture.Context);
        using var server = new EngineProtocolServer(fixture.Host, fixture.Role.Runtime, channel);
        using var client = new EngineClient(channel, fixture.Context);
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        client.DiagnosticLog.Warning("ui warning", new InvalidOperationException("reason"));
        client.DiagnosticLog.Info("ui information");

        var request = client.GetRecentLogAsync();
        fixture.Context.Wait(request);
        var log = request.Result.RecentLog!;
        Assert.Contains(log, line => line.Contains("[WARN] ui warning | InvalidOperationException: reason", StringComparison.Ordinal));
        Assert.DoesNotContain(log, line => line.Contains("ui information", StringComparison.Ordinal));
    }

    [Fact]
    public void SecurityDescriptorIsProtectedAndContainsOnlyTwoPrincipals()
    {
        var security = NamedPipeEngineListener.CreateSecurity();
        var rules = security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.IO.Pipes.PipeAccessRule>().ToArray();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(2, rules.Length);
        Assert.Contains(rules, rule => rule.IdentityReference.Equals(System.Security.Principal.WindowsIdentity.GetCurrent().User));
        Assert.Contains(rules, rule => rule.IdentityReference.Equals(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null)));
    }

    private sealed class Events(List<string> steps) : IEngineSystemEvents
    {
        public Action<int>? Foreground;
        public Action? Ending;
        public void InstallForeground(Action<int> action) { steps.Add("InstallForeground"); Foreground = action; }
        public void SubscribeSessionEnding(Action action) { steps.Add("SubscribeSessionEnding"); Ending = action; }
        public void RemoveForeground() => steps.Add("RemoveForeground");
        public void Dispose() => steps.Add("DisposeEvents");
    }
}
