using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace MuseRAM.App.Tests;

internal static class NativeTrayProbe
{
    internal static int Run(string directory, bool old)
    {
        if (old) Original(directory);
        else Native(directory);
        var names = AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name!).Order().ToArray();
        Console.WriteLine(string.Join("\n", names));
        var forbidden = new[] { "System.Windows.Forms", "System.Windows.Forms.Primitives", "System.Drawing.Common",
            "PresentationFramework", "PresentationCore", "WindowsBase", "System.Xaml" };
        return !old && names.Intersect(forbidden).Any() ? 3 : 0;
    }
    internal static int PixelParity()
    {
        var pixels = 0;
        for (var percent = 0; percent <= 100; percent++)
        {
            using var expected = TrayMemoryIconController.RenderBitmap(percent);
            var actual = NativeMemoryIcon.RenderPixels(percent);
            for (var y = 0; y < 32; y++)
                for (var x = 0; x < 32; x++, pixels++)
                {
                    var e = unchecked((uint)expected.GetPixel(x, y).ToArgb());
                    if (e == actual[y * 32 + x]) continue;
                    Console.WriteLine($"percent={percent}, ({x},{y}): expected {e:X8}, actual {actual[y * 32 + x]:X8}");
                    return 4;
                }
        }
        Console.WriteLine($"101 icons, {pixels} pixels equal");
        return 0;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Original(string directory)
    {
        // Baseline executes the old renderer and hidden Forms window, never a real tray icon.
        using var context = new System.Windows.Forms.WindowsFormsSynchronizationContext();
        using var timer = new System.Windows.Forms.Timer();
        using var bitmap = TrayMemoryIconController.RenderBitmap(42);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var engine = new EngineHost("tray-probe", directory, () => []);
            engine.Settings.DiagnosticDataCollectionEnabled = engine.Settings.RuntimeProgressPersistenceEnabled = false;
            using var role = new EngineHostRole(engine, context, buildId: "probe");
            role.Prepare();
            void Wait(Task task)
            {
                while (!task.IsCompleted) System.Windows.Forms.Application.DoEvents();
                task.GetAwaiter().GetResult();
            }
            Wait(role.StartAsync());
            Wait(role.CloseAsync());
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Native(string directory)
    {
        using var styles = new NativeVisualStyles();
        using var loop = new NativeMessageLoop();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(loop);
        try
        {
            var engine = new EngineHost("tray-probe", directory, () => []);
            engine.Settings.DiagnosticDataCollectionEnabled = engine.Settings.RuntimeProgressPersistenceEnabled = false;
            using var role = new EngineHostRole(engine, loop, buildId: "probe");
            using var host = new EngineRoleHost(loop, role, false, null, new NativeTrayTests.Shell(false), new ProbeMenu());
            host.PrepareStartup(host.CreateTray);
            var tray = (NativeTrayIconHost)typeof(EngineRoleHost).GetField("_tray", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(host)!;
            loop.PumpUntil(role.StartAsync());
            for (var i = 0; i < 101; i++) tray.UpdateTrayMemoryIcon(true, i, "probe");
            tray.ShowBalloonTip(5000, "title", "message", NativeBalloonIcon.Info);
            using var menu = new NativeTrayMenu(loop.Handle, new ProbeMenu());
            menu.Show(NativeTrayMenu.Build("en", 1, true, false, false), new() { X = 10, Y = 20 });
            loop.PumpUntil(host.RequestExitAsync());
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    internal sealed class ProbeMenu : INativeTrayMenuApi
    {
        internal List<string> Calls { get; } = [];
        public nint Create() { Calls.Add("Create"); return 77; }
        public bool Append(nint menu, uint flags, nuint id, string text) { Calls.Add($"Append:{menu}:{flags}:{id}:{text}"); return true; }
        public bool Foreground(nint window) { Calls.Add($"Foreground:{window}"); return true; }
        public uint Track(nint menu, uint flags, int x, int y, nint owner) { Calls.Add($"Track:{menu}:{flags}:{x}:{y}:{owner}"); return 2; }
        public bool PostNull(nint window) { Calls.Add($"PostNull:{window}"); return true; }
        public bool Destroy(nint menu) { Calls.Add($"Destroy:{menu}"); return true; }
    }
}

[Collection("Native tray")]
public sealed class NativeTrayAssemblyTests
{
    [Fact]
    public async Task EngineRoleAndTrayOperationsLoadNoUiOrDrawingAssemblies()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MuseRAM-native-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT")!, "dotnet.exe");
        var reports = new List<string>();
        foreach (var mode in new[] { "--old-tray", "--native-tray" })
        {
            var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(typeof(EngineMemoryProbe).Assembly.Location);
            start.ArgumentList.Add(mode); start.ArgumentList.Add(directory);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var evidence = await output + await error;
            reports.Add(evidence);
            var destination = Environment.GetEnvironmentVariable("MUSERAM_NATIVE_REPORT");
            if (destination is not null) File.WriteAllText(destination + mode + ".txt", evidence);
            Assert.True(process.ExitCode == 0, evidence);
        }
        Assert.Contains("System.Windows.Forms", reports[0]);
        Assert.Contains("System.Drawing.Common", reports[0]);
        Assert.DoesNotContain("System.Windows.Forms", reports[1]);
        Assert.DoesNotContain("System.Drawing.Common", reports[1]);
    }

    [Fact]
    public void MenuUsesSharedWindowAndPreservesFlagsOrderAndCleanup()
    {
        var api = new NativeTrayProbe.ProbeMenu();
        using var menu = new NativeTrayMenu(123, api);
        Assert.Equal(2u, menu.Show([new(1, "Open", true), new(2, "Optimize", false)], new() { X = -10, Y = 20 }));
        Assert.Equal(new[] { "Create", "Append:77:0:1:Open", "Append:77:3:2:Optimize", "Foreground:123", "Track:77:386:-10:20:123", "PostNull:123", "Destroy:77" }, api.Calls);
    }
}
