using System.Diagnostics;
using System.Runtime.InteropServices;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

[CollectionDefinition("Native tray", DisableParallelization = true)]
public sealed class NativeTrayCollection { }

[Collection("Native tray")]
public sealed class NativeTrayTests
{
    // The WinForms oracle's text output depends on process-wide state left by other tests in the
    // full run (seen after the 15/10.5 px change). Compare in a clean child process instead.
    [Fact]
    public async Task EveryArgbPixelMatchesOriginalRendererInCleanProcess()
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, "dotnet.exe");
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(EngineMemoryProbe).Assembly.Location);
        start.ArgumentList.Add("--pixel-parity"); start.ArgumentList.Add("-");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var evidence = await output + await error;
        Assert.True(process.ExitCode == 0, evidence);
        Assert.Contains("101 icons, 103424 pixels equal", evidence);
    }

    [Fact]
    public void PostIsFifoSendIsSynchronousAndExitDrainsAcceptedWork()
    {
        using var loop = new NativeMessageLoop();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(loop);
        try
        {
            var thread = Environment.CurrentManagedThreadId;
            var values = new List<int>();
            loop.Post(_ => { Assert.Equal(thread, Environment.CurrentManagedThreadId); values.Add(1); }, null);
            var worker = Task.Run(() =>
            {
                loop.Post(_ => values.Add(2), null);
                loop.Send(_ => { Assert.Equal(thread, Environment.CurrentManagedThreadId); values.Add(3); }, null);
                Assert.Equal(3, values.Count);
                Assert.Throws<ArgumentException>(() => loop.Send(_ => throw new ArgumentException("send"), null));
            });
            loop.PumpUntil(worker);
            loop.Send(_ => values.Add(4), null);
            loop.Post(_ => values.Add(5), null);
            loop.ExitThread();
            Assert.Equal(new[] { 1, 2, 3, 4, 5 }, values);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void NativeRunDispatchesAsyncContinuationsAndStopsOnlyAfterExit()
    {
        using var loop = new NativeMessageLoop();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(loop);
        try
        {
            var done = false;
            loop.Post(async _ => { await Task.Delay(20); done = true; loop.ExitThread(); }, null);
            loop.Run();
            Assert.True(done);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    [Fact]
    public void TimerStartStopRestartAndIntervalChangesStayOnMessageThread()
    {
        using var loop = new NativeMessageLoop();
        using var timer = new NativeMessageTimer(loop, 20);
        var owner = Environment.CurrentManagedThreadId;
        var count = 0;
        var first = new TaskCompletionSource();
        timer.Tick += (_, _) => { Assert.Equal(owner, Environment.CurrentManagedThreadId); count++; timer.Stop(); first.TrySetResult(); };
        timer.Start(); timer.Start();
        loop.PumpUntil(first.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, count);
        Assert.False(timer.Enabled);
        timer.OnTick(); Assert.Equal(1, count);
        timer.Interval = 40;
        timer.Start(); timer.Interval = 30;
        Assert.True(timer.Enabled);
        var stop = Task.Delay(100);
        loop.PumpUntil(stop);
        Assert.Equal(2, count);
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Interval = 0);
    }

    [Fact]
    public void CallbackDoubleClickAndRightClickMatchNotifyIconOrder()
    {
        using var loop = new NativeMessageLoop();
        var shell = new Shell();
        using var tray = new NativeTrayIconHost(loop, new Log(), shell, () => NativeApplicationIcon.Load(loop.Handle));
        var events = new List<string>();
        tray.Clicked += button => events.Add(button.ToString());
        tray.DoubleClicked += (_, _) => events.Add("Double");
        void Mouse(uint message) => tray.OnMessage(NativeMessageLoop.TrayMessage, 1, (nint)message);
        Mouse(0x201); Mouse(0x202); Mouse(0x203); Mouse(0x202); Mouse(0x205);
        Assert.Equal(new[] { "Left", "Double", "Right" }, events);
        Assert.Equal(0u, shell.Calls[0].Operation);
        Assert.Equal(7u, shell.Calls[0].Data.Flags);
        tray.UpdateTrayMemoryIcon(true, 37, "latest");
        var icon = shell.Calls[^1].Data.Icon;
        tray.OnMessage(loop.TaskbarCreated, 0, 0);
        // Re-add without removing first: removing makes MyDock forget the icon's position.
        Assert.Equal(0u, shell.Calls[^1].Operation);
        Assert.Equal(icon, shell.Calls[^1].Data.Icon);
        Assert.Equal("latest", shell.Calls[^1].Data.Tip);
        tray.Dispose(); tray.Dispose();
        Assert.Equal(2u, shell.Calls[^1].Operation);
        Assert.Single(shell.Calls.Where(call => call.Operation == 2));
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)]
    public void BalloonParametersMatchNativeFixedBuffers(int iconValue)
    {
        using var loop = new NativeMessageLoop();
        var shell = new Shell();
        using var tray = new NativeTrayIconHost(loop, new Log(), shell);
        var icon = (NativeBalloonIcon)iconValue;
        tray.ShowBalloonTip(5000, new string('t', 80), new string('m', 300), icon);
        var call = shell.Calls[^1];
        Assert.Equal(1u, call.Operation); Assert.Equal(0x10u, call.Data.Flags);
        Assert.Equal(5000u, call.Data.Timeout); Assert.Equal(icon, call.Data.InfoFlags);
        Assert.Equal(63, call.Data.InfoTitle.Length); Assert.Equal(255, call.Data.Info.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => tray.ShowBalloonTip(-1, "a", "b", icon));
        Assert.Throws<ArgumentException>(() => tray.ShowBalloonTip(0, "a", "", icon));
    }

    [Fact]
    public void RepeatedUpdatesReleaseIconFontGraphicsAndWindowHandles()
    {
        using var loop = new NativeMessageLoop();
        var shell = new Shell(false);
        using var tray = new NativeTrayIconHost(loop, new Log(), shell);
        for (var i = 0; i < 110; i++) tray.UpdateTrayMemoryIcon(true, i % 101, "memory");
        var process = Process.GetCurrentProcess().Handle;
        var gdi = GetGuiResources(process, 0); var user = GetGuiResources(process, 1);
        for (var i = 0; i < 2020; i++) tray.UpdateTrayMemoryIcon(true, i % 101, "memory");
        Assert.InRange(GetGuiResources(process, 0), 0u, gdi + 2);
        Assert.InRange(GetGuiResources(process, 1), 0u, user + 2);
    }

    [Fact]
    public void PostingFlowsExecutionContextAndPreservesOwnerSynchronizationContext()
    {
        using var loop = new NativeMessageLoop();
        var local = new AsyncLocal<string>();
        var worker = Task.Run(() =>
        {
            local.Value = "poster";
            loop.Post(_ => { Assert.Equal("poster", local.Value); Assert.Same(loop, SynchronizationContext.Current); }, null);
        });
        loop.PumpUntil(worker);
        Assert.Null(local.Value);
    }

    [Fact]
    public void CallbackExceptionsCanContinueWhileSendExceptionsReturnToCaller()
    {
        using var loop = new NativeMessageLoop();
        var errors = new List<Exception>();
        loop.ExceptionHandler = errors.Add;
        var continued = false;
        loop.Post(_ => throw new ArgumentException("post"), null);
        loop.Post(_ => continued = true, null);
        loop.Drain();
        Assert.True(continued);
        Assert.IsType<ArgumentException>(Assert.Single(errors));
    }

    [Theory]
    [InlineData(false, 2, false)] [InlineData(true, 2, false)] [InlineData(true, 3, true)]
    public void DefaultThreadExceptionDecisionsPreserveContinueQuitAndNoninteractive(bool interactive, int result, bool exits)
    {
        var shown = false; var quit = false;
        NativeThreadException.Handle(new Exception("test"), interactive, _ => { shown = true; return result; }, () => quit = true);
        Assert.Equal(interactive, shown); Assert.Equal(exits, quit);
    }
    [Fact]
    public void ApplicationIconResourceIsPresentInBuiltExeWithoutLaunchingIt()
    {
        var executable = Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location)!, "MuseRAM.exe");
        var module = LoadLibraryEx(executable, 0, 2 | 0x20); // data/image resource only; no code runs
        Assert.NotEqual(0, module);
        try
        {
            var icon = LoadImage(module, 32512, 1, 16, 16, 0);
            Assert.NotEqual(0, icon);
            NativeApplicationIcon.Destroy(icon);
        }
        finally { FreeLibrary(module); }
    }

    [Fact]
    public void NativeVisualStylesActivatesV6AndNotifyIconLayoutMatchesWindowsAbi()
    {
        using var styles = new NativeVisualStyles();
        // GetCurrentActCtx proves activation independent of process manifest.
        Assert.True(GetCurrentActCtx(out var context));
        Assert.NotEqual(0, context);
        ReleaseActCtx(context);
        var module = LoadLibraryEx("comctl32.dll", 0, 0);
        Assert.NotEqual(0, module);
        try { Assert.NotEqual(0, GetProcAddress(module, "TaskDialogIndirect")); }
        finally { FreeLibrary(module); }
        Assert.Equal(IntPtr.Size == 8 ? 976 : 956, Marshal.SizeOf<NativeNotifyIconData>());
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadLibraryExW")] private static extern nint LoadLibraryEx(string path, nint file, uint flags);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(nint module);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)] private static extern nint GetProcAddress(nint module, string name);
    [DllImport("user32.dll", EntryPoint = "LoadImageW")] private static extern nint LoadImage(nint module, nint name, uint type, int width, int height, uint flags);
    [DllImport("kernel32.dll")] private static extern bool GetCurrentActCtx(out nint context);
    [DllImport("kernel32.dll")] private static extern void ReleaseActCtx(nint context);
    [Fact]
    public void DisposeCompletesAcceptedCrossThreadSendBeforeDestroyingWindow()
    {
        var loop = new NativeMessageLoop();
        var owner = Environment.CurrentManagedThreadId;
        var pending = Task.Run(() => loop.Send(_ => Assert.Equal(owner, Environment.CurrentManagedThreadId), null));
        var watch = Stopwatch.StartNew();
        while (!HasPostedMessage(loop.Handle) && watch.Elapsed < TimeSpan.FromSeconds(3)) Thread.Yield();
        loop.Dispose();
        Assert.True(pending.Wait(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, loop.Handle);
        Assert.Throws<ObjectDisposedException>(() => loop.Post(_ => { }, null));
    }
    private static bool HasPostedMessage(nint window) => NativeMethods.PeekMessage(out _, window, NativeMessageLoop.WorkMessage, NativeMessageLoop.WorkMessage, 0);

    [Fact]
    public void DisabledMemoryModeRestoresApplicationIconAndDpiReloadKeepsLatestTooltip()
    {
        using var loop = new NativeMessageLoop();
        var shell = new Shell(); var loads = 0;
        using var tray = new NativeTrayIconHost(loop, new Log(), shell, () => { loads++; return NativeApplicationIcon.Load(loop.Handle); });
        var application = shell.Calls[^1].Data.Icon;
        tray.UpdateTrayMemoryIcon(true, 42, "42");
        var dynamic = shell.Calls[^1].Data.Icon;
        tray.UpdateTrayMemoryIcon(true, 42, "latest");
        Assert.Equal(dynamic, shell.Calls[^1].Data.Icon);
        tray.OnMessage(0x2E0, 0, 0);
        Assert.Equal(2, loads); Assert.Equal(dynamic, shell.Calls[^1].Data.Icon);
        Assert.Equal("latest", shell.Calls[^1].Data.Tip);
        tray.UpdateTrayMemoryIcon(false, 42, new string('t', 100));
        Assert.Equal(63, shell.Calls[^1].Data.Tip.Length);
        Assert.NotEqual(dynamic, shell.Calls[^1].Data.Icon);
        Assert.NotEqual(0, application);
    }
    internal sealed class Shell(bool record = true) : INativeTrayShell
    {
        internal List<(uint Operation, NativeNotifyIconData Data)> Calls { get; } = [];
        public bool Notify(uint operation, ref NativeNotifyIconData data) { if (record) Calls.Add((operation, data)); return true; }
    }
    internal sealed class Log : IDiagnosticWriter
    {
        public void Info(string message) { }
        public void Warning(string message, Exception? exception = null) { }
        public void Error(string message, Exception? exception = null) { }
    }
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint flags);
}
