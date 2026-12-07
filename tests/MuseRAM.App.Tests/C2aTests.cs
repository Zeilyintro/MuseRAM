using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using MuseRAM.App;
using MuseRAM.Core;
using MuseRAM.Engine.Protocol;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

[CollectionDefinition("C2a allocation", DisableParallelization = true)]
public sealed class C2aAllocationCollection;

[Collection("C2a allocation")]
#pragma warning disable xUnit1031 // MemoryStream completes synchronously; measuring on one thread is intentional.
public sealed class C2aTests(ITestOutputHelper output)
{
    [Fact]
    public void FlyoutStartupDoesNotShowMainAndOpeningMainPrecedesHidingFlyout()
    {
        var steps = new List<string>();
        var startup = InterfacePresentation.Startup(["--ui", "--flyout"]);
        InterfacePresentation.Present(InterfacePresentation.Action(startup.Flyout, false, false, false),
            () => steps.Add("main"), () => steps.Add("flyout"), () => steps.Add("hide"), () => steps.Add("cancel"));
        Assert.Equal(new[] { "flyout" }, steps);
        steps.Clear();
        InterfacePresentation.Present(InterfacePresentationAction.Main,
            () => steps.Add("main"), () => steps.Add("flyout"), () => steps.Add("hide"), () => steps.Add("cancel"));
        Assert.Equal(new[] { "main", "hide" }, steps);
    }

    [Theory]
    [InlineData(true, true, true, false, "HideFlyout")]
    [InlineData(true, true, false, false, "ShowFlyout")]
    [InlineData(true, false, false, false, "ShowFlyout")]
    [InlineData(true, true, false, true, "Ignore")]
    [InlineData(false, true, true, true, "Main")]
    public void PresentationPreservesToggleDebounceAndDoubleClick(bool flyout, bool toggle, bool visible, bool justHidden, string expected) =>
        Assert.Equal(expected, InterfacePresentation.Action(flyout, toggle, visible, justHidden).ToString());

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LaunchAndConnectedActionsCarryTheSameTargetAndAnchor(bool openMain, bool connected)
    {
        InterfaceOpenRequest? started = null, activated = null;
        using var controller = new InterfaceProcessController(r => { started = r; return new FakeProcess(); }, r => activated = r);
        var request = new InterfaceOpenRequest(1, "TrayLeft", !openMain, 123, new(-1800, 900));
        controller.Open(request);
        Assert.Equal(request, started);
        controller.Connected = connected;
        controller.Open(request);
        Assert.Equal(connected ? request : null, activated);
        Assert.Equal(!openMain, started!.Flyout);
    }

    [Fact]
    public void DoubleClickWhileStartingPreservesPendingMainWithoutAnotherProcess()
    {
        var count = 0;
        using var controller = new InterfaceProcessController(_ => { count++; return new FakeProcess(); }, _ => { });
        controller.Open(new(1, "TrayLeft", true, 1));
        var main = new InterfaceOpenRequest(2, "TrayDouble", false, 2);
        Assert.False(controller.Open(main));
        Assert.Equal(main, controller.TakePendingMain());
        Assert.Null(controller.TakePendingMain());
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("-1920,1080", -1920, 1080)]
    [InlineData("0,-300", 0, -300)]
    public void StartupParsesPhysicalAnchorWithoutLosingNegativeMonitorCoordinates(string anchor, int x, int y)
    {
        var request = InterfacePresentation.Startup(["--ui", "--flyout", "--anchor", anchor, "--open-id", "42"]);
        Assert.True(request.Flyout);
        Assert.Equal(42, request.Id);
        Assert.Equal(new(x, y), request.Anchor);
        Assert.False(InterfacePresentation.Startup(["--ui"]).Flyout);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("1,2,3")]
    [InlineData("2147483648,0")]
    [InlineData("one,two")]
    public void InvalidAnchorFallsBackToCursor(string? value) => Assert.Null(InterfacePresentation.ParseAnchor(value));

    [Theory]
    [InlineData(96, 96, -1920, 1080)]
    [InlineData(144, 192, -1280, 540)]
    [InlineData(192, 144, -960, 720)]
    public void DpiConversionUsesBothTargetMonitorAxes(double dpiX, double dpiY, double expectedX, double expectedY) =>
        Assert.Equal((expectedX, expectedY), InterfacePresentation.ToDips(-1920, 1080, dpiX, dpiY));

    [Theory]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    public void InterfaceExitsOnlyWhenBothPresentationsAreHidden(bool main, bool flyout, bool transition, bool exit) =>
        Assert.Equal(exit, InterfacePresentation.ShouldExit(main, flyout, transition));

    [Theory]
    [InlineData("zh-CN", 0, true, false, false)]
    [InlineData("en", 3, true, true, false)]
    [InlineData("en", 1, false, false, false)]
    [InlineData("zh-CN", 1, true, false, true)]
    public void NativeMenuModelsVisibilityLanguageAndEnablement(string language, int frozen, bool ready, bool busy, bool closing)
    {
        var menu = NativeTrayMenu.Build(language, frozen, ready, busy, closing);
        var texts = UiTextCatalog.For(UiLanguageCatalog.FromCode(language));
        Assert.Equal(texts["TrayOpen"], menu[0].Text);
        Assert.Equal(texts["TrayOptimize"], menu[1].Text);
        Assert.Equal(ready && !busy && !closing, menu[1].Enabled);
        Assert.Equal(frozen > 0, menu.Any(i => i.Id == NativeTrayMenu.Thaw));
        if (frozen > 0)
        {
            Assert.Equal(texts["ThawAllApplications"], menu[2].Text);
            Assert.Equal(ready && !closing, menu[2].Enabled);
        }
        Assert.Equal(texts["TrayExit"], menu[^1].Text);
        Assert.True(menu[^1].Enabled);
    }

    [Fact]
    public void TimingsAreCumulativeInvariantAndRejectOutOfOrderStages()
    {
        var tick = Stopwatch.Frequency / 1000;
        var request = new InterfaceOpenRequest(1, "TrayLeft", true, 100 * tick);
        var timing = new InterfaceOpenTiming(request, true, 110 * tick);
        var report = new InterfaceOpenReport(1, 130 * tick, 160 * tick, 200 * tick);
        Assert.Equal("Interface open: trigger=TrayLeft, target=Flyout, cold=true, process start 10.000 ms, connected 30.000 ms, window created 60.000 ms, first frame 100.000 ms, total 100.000 ms.", timing.Format(report));
        Assert.Throws<ArgumentException>(() => timing.Format(report with { ConnectedAt = 105 * tick }));
        var warm = new InterfaceOpenTiming(request with { Flyout = false, Trigger = "Relaunch" }, false, 101 * tick);
        Assert.Contains("target=Main, cold=false, process start 1.000 ms, connected 1.000 ms, window created 1.000 ms", warm.Format(report with { ConnectedAt = 0, WindowCreatedAt = 0 }));
    }

    [Fact]
    public void OpenAndTimingReportsSurviveActualProtocolDispatch()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var openCount = 0;
        var hiddenCount = 0;
        InterfaceOpenReport? actual = null;
        fixture.Role.InterfaceOpenRequested += () => openCount++;
        fixture.Role.FlyoutHidden += () => hiddenCount++;
        fixture.Role.InterfaceOpened += r => actual = r;
        fixture.Context.Wait(client.RequestInterfaceOpenAsync());
        fixture.Context.Wait(client.FlyoutHiddenAsync());
        var report = new InterfaceOpenReport(3, 10, 20, 30);
        fixture.Context.Wait(client.InterfaceOpenedAsync(report));
        Assert.Equal(1, openCount);
        Assert.Equal(1, hiddenCount);
        Assert.Equal(report, actual);
    }

    [Fact]
    public void ReusableFramesAreByteIdenticalAndSmallFramesRetainStorage()
    {
        using var buffer = new EngineFrameBuffer();
        foreach (var message in Messages())
        {
            Assert.Equal(EngineMessageCodec.Encode(message), buffer.Encode(message).ToArray());
            var storage = buffer.Storage;
            Assert.Equal(EngineMessageCodec.Encode(message), buffer.Encode(message).ToArray());
            Assert.Same(storage, buffer.Storage);
            Assert.Equal(EngineDecodeStatus.Success, EngineMessageCodec.Decode(buffer.Encode(message).Span, out _).Status);
        }
        buffer.Dispose();
        Assert.Null(buffer.Storage);
        Assert.Equal(0, buffer.Capacity);
    }

    [Fact]
    public async Task ReadBufferReusesStorageAndShrinksAfterLargeFrame()
    {
        using var buffer = new EngineFrameBuffer();
        var message = new EngineMessage { Kind = EngineMessageKind.Event, Event = new(EngineEventKind.Status, "test") };
        var frame = EngineMessageCodec.Encode(message);
        using var stream = new MemoryStream(frame.Concat(frame).ToArray());
        Assert.Equal(EngineDecodeStatus.Success, (await buffer.ReadAsync(stream)).Status);
        var storage = buffer.Storage;
        Assert.Equal(EngineDecodeStatus.Success, (await buffer.ReadAsync(stream)).Status);
        Assert.Same(storage, buffer.Storage);
        using var big = new MemoryStream(EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Event,
            Event = new(EngineEventKind.Status, new string('x', EngineFrameBuffer.RetainedCapacityLimit + 100)) }));
        Assert.Equal(EngineDecodeStatus.Success, (await buffer.ReadAsync(big)).Status);
        Assert.True(buffer.Capacity > EngineFrameBuffer.RetainedCapacityLimit);
        buffer.ReleaseOversized();
        Assert.Equal(0, buffer.Capacity);
        Assert.Null(buffer.Storage);
    }

    [Fact]
    public void WriterShrinksAndEnforcesActualPayloadLimit()
    {
        using var buffer = new EngineFrameBuffer();
        buffer.Encode(new() { Kind = EngineMessageKind.Event,
            Event = new(EngineEventKind.Status, new string('x', EngineFrameBuffer.RetainedCapacityLimit + 1)) });
        buffer.ReleaseOversized();
        Assert.Equal(0, buffer.Capacity);
        Assert.Throws<ArgumentException>(() => buffer.Encode(new() { Kind = EngineMessageKind.Event,
            Event = new(EngineEventKind.Status, new string('x', EngineMessageCodec.MaximumPayloadBytes + 1)) }));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"ProtocolVersion\":\"1\"}")]
    [InlineData("{\"ProtocolVersion\":99,\"Hello\":[]}")]
    [InlineData("{\"ProtocolVersion\":1,\"ProtocolVersion\":99}")]
    [InlineData("{\"ProtocolVersion\":99,\"ProtocolVersion\":null}")]
    [InlineData("{\"nested\":{\"ProtocolVersion\":99},\"ProtocolVersion\":1,\"Kind\":0,\"Hello\":{}}")]
    [InlineData("{\"ProtocolVersion\":99,\"unclosed\":")]
    [InlineData("{\"ProtocolVersion\":99} {}")]
    public async Task VersionValidationMatchesBaselineWithoutJsonDocumentCopy(string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var frame = new byte[payload.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        var expected = C2aBaselineCodec.Decode(frame, out var oldConsumed);
        var actual = EngineMessageCodec.Decode(frame, out var newConsumed);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(oldConsumed, newConsumed);
        using var buffer = new EngineFrameBuffer();
        using var input = new MemoryStream(frame);
        Assert.Equal(expected.Status, (await buffer.ReadAsync(input)).Status);
    }

    [Fact]
    public void TransportDisconnectDropsBothBuffersAfterLoopsFinish()
    {
        using var context = new EnginePipeTests.Pump();
        using var pipe = new FakePipe();
        using var transport = new NamedPipeEngineTransport(pipe, true, context, null);
        transport.Start();
        Assert.True(transport.SendToClient(new() { Kind = EngineMessageKind.Hello, Hello = new() }));
        context.Wait(pipe.Written.Task);
        Assert.True(transport.WriteBuffer.Capacity > 0);
        transport.Dispose();
        context.Wait(transport.Completion);
        Assert.Null(transport.WriteBuffer.Storage);
        Assert.Null(transport.ReadBuffer.Storage);
    }

    [Fact]
    public void AllocationComparisonFiftyFramesPerPayload()
    {
        foreach (var (name, message) in new[] { "200 apps / 600 processes", "learning ~1 MB", "health 168 hours" }.Zip(Messages()))
        {
            var frame = EngineMessageCodec.Encode(message);
            using var write = new EngineFrameBuffer();
            using var read = new EngineFrameBuffer();
            using var input = new MemoryStream(frame, writable: false);
            // Warm serializer metadata, JIT and connection storage before measuring steady state.
            C2aBaselineCodec.Decode(C2aBaselineCodec.Encode(message), out _);
            write.Encode(message);
            read.ReadAsync(input).GetAwaiter().GetResult();
            foreach (var modern in new[] { false, true })
            {
                var encode = Measure(() =>
                {
                    if (modern) { write.Encode(message); write.ReleaseOversized(); } else C2aBaselineCodec.Encode(message);
                });
                var decode = Measure(() =>
                {
                    input.Position = 0;
                    var result = modern ? read.ReadAsync(input).GetAwaiter().GetResult()
                        : C2aBaselineCodec.ReadAsync(input).GetAwaiter().GetResult();
                    if (result.Status != EngineDecodeStatus.Success) throw new InvalidOperationException(result.Status.ToString());
                    if (modern) read.ReleaseOversized();
                });
                output.WriteLine($"ALLOC|{name}|{frame.Length}|{(modern ? "after" : "before")}|encode={encode.Bytes}|decode={decode.Bytes}|total={encode.Bytes + decode.Bytes}|gen2={encode.Gen2 + decode.Gen2}|lohDelta={encode.LohDelta + decode.LohDelta}");
            }
        }
    }

    private static (long Bytes, int Gen2, long LohDelta) Measure(Action action)
    {
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        var loh = GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes;
        var gen2 = GC.CollectionCount(2);
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 50; i++) action();
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        return (bytes, GC.CollectionCount(2) - gen2, GC.GetGCMemoryInfo().GenerationInfo[3].SizeAfterBytes - loh);
    }

    private static EngineMessage[] Messages()
    {
        var families = Enumerable.Range(0, 200).Select(i => new ProcessFamilySnapshot("app" + i, "Application " + i, @"C:\Apps",
            Enumerable.Range(0, 3).Select(j => new ProcessSnapshot(1000 + i * 3 + j, "app" + i, @"C:\Apps\app" + i + ".exe",
                null, 100L << 20, .1, 2, false, false, true, 90, 133000000000000000L + i * 3 + j)).ToArray())).ToArray();
        // A normal learning DTO with ~1 MiB of deterministic identifier data; no real user data.
        var ids = Enumerable.Range(0, 8192).Select(i => i.ToString("x8") + new string('a', 120)).ToArray();
        return
        [
            new() { Kind = EngineMessageKind.ProcessSnapshot, Revision = 1, ProcessSnapshot = new() { Revision = 1, Families = families } },
            new() { Kind = EngineMessageKind.Response, RequestId = 1, Response = new(EngineResponseStatus.Success, Learning: new([], [], ids, [], [])) },
            new() { Kind = EngineMessageKind.Response, RequestId = 1, Response = new(EngineResponseStatus.Success, HealthHours: EnginePipeTests.CreateHealthHours()) }
        ];
    }

    private sealed class FakeProcess : IInterfaceProcess
    {
        public int Id => 42;
        public bool HasExited => false;
        public void Dispose() { }
    }

    private sealed class FakePipe() : PipeStream(PipeDirection.InOut, 0)
    {
        internal TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        { Written.TrySetResult(); return ValueTask.CompletedTask; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { await Task.Delay(Timeout.Infinite, token); return 0; }
    }
}
