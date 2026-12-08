using System.Runtime.InteropServices;

namespace MuseRAM.App;

internal static class EngineProgram
{
    [STAThread]
    public static int Main(string[] args)
    {
        // No process-wide AppUserModelID here: this process owns the tray icon, and tray replacements
        // such as MyDock then key the icon by that ID instead of the exe path when they restart, which
        // loses its position and its show/hide switch. The UI windows carry the ID for the taskbar.
        if (UpdateCompletionService.IsRequested(args)) AppDataPaths.MigrateLegacyAuxiliaryFiles();
        return Run(args, EngineRoleHost.Run, UpdateCompletionService.TryCompleteAsync,
            exception =>
            {
                var enabled = new LocalSettingsStore().Load().DiagnosticDataCollectionEnabled;
                new DiagnosticLog(isEnabled: () => enabled).Error("Update replacement failed.", exception);
            }, ShowUpdateFailure);
    }

    internal static int Run(string[] args, Func<string[], int> engine,
        Func<IReadOnlyList<string>, Task<bool>> complete, Action<Exception> log, Action<string> showFailure)
    {
        if (!UpdateCompletionService.IsRequested(args)) return engine(args);
        try
        {
            if (!complete(args).GetAwaiter().GetResult())
                throw new InvalidOperationException("更新启动参数无效。");
            return 0;
        }
        catch (Exception exception)
        {
            log(exception);
            showFailure(exception.Message);
            return 1;
        }
    }

    private static void ShowUpdateFailure(string message) =>
        MessageBoxW(0, message, "MuseRAM 更新失败", 0x10);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
