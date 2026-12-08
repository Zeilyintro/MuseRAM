using System.Runtime.CompilerServices;

namespace MuseRAM.App;

internal static class Program
{
    internal static long EnteredAt { get; private set; }
    [STAThread]
    public static int Main(string[] args)
    {
        EnteredAt = System.Diagnostics.Stopwatch.GetTimestamp();
        TaskbarIdentity.SetProcessIdentity();
        return SelectRole(args) == ProcessRole.Interface ? RunWpf() : ForwardToEngine();
    }

    internal static ProcessRole SelectRole(string[] args) => args.Contains("--ui", StringComparer.Ordinal)
        ? ProcessRole.Interface : ProcessRole.Engine;

    internal static int ForwardToEngine(Func<System.Diagnostics.ProcessStartInfo, bool>? start = null,
        Action<Exception>? failed = null, string? directory = null)
    {
        try
        {
            var path = System.IO.Path.Combine(directory ?? AppContext.BaseDirectory, "MuseRAM.exe");
            if (!System.IO.File.Exists(path)) throw new System.IO.FileNotFoundException("找不到 MuseRAM.exe。", path);
            var info = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true };
            if (!(start?.Invoke(info) ?? System.Diagnostics.Process.Start(info) is not null))
                throw new InvalidOperationException("无法启动 MuseRAM。");
            return 0;
        }
        catch (Exception exception)
        {
            if (failed is not null) failed(exception);
            else ShowEngineFailure(exception);
            return 1;
        }
    }

    private static void ShowEngineFailure(Exception exception)
    {
        var settings = new LocalSettingsStore().Load();
        var text = UiTextCatalog.For(UiLanguageCatalog.FromCode(settings.LanguageCode));
        StartupThemedDialog.Show(text["EngineStartupFailureTitle"],
            text["EngineStartupFailureMessage"] + "\n" + exception.Message,
            text["DialogOk"], SystemThemeService.IsLightTheme(), error: true,
            family: ThemePalette.Parse(settings.ColorTheme));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpf()
    {
        // Resolve the generated entry only on the normal path. A delegate preserves its
        // exception semantics; command-line arguments remain owned by the generated entry.
        var entry = typeof(Program).Assembly.GetType(typeof(Program).Namespace + ".App", throwOnError: true)!
            .GetMethod("Main", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        entry.CreateDelegate<Action>()();
        return Environment.ExitCode;
    }
}

internal enum ProcessRole { Engine, Interface, UpdateCompletion }
