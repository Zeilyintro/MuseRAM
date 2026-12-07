using System.Diagnostics;
using System.IO;
using System.Windows;

namespace MuseRAM.App;

public partial class App : System.Windows.Application
{
    private SingleInstanceGuard? _singleInstance;

    static App()
    {
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.DisableStylusAndTouchSupport", true);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        var appResourcesAt = Stopwatch.GetTimestamp();
        HoverTip.Install();
        SmoothScroll.Install();
        base.OnStartup(e);
        if (UpdateCompletionService.IsRequested(e.Args))
        {
            AppDataPaths.MigrateLegacyAuxiliaryFiles();
            try
            {
                if (!await UpdateCompletionService.TryCompleteAsync(e.Args))
                    throw new InvalidOperationException("更新启动参数无效。");
                Shutdown();
                return;
            }
            catch (Exception exception)
            {
                var diagnosticEnabled = new LocalSettingsStore().Load().DiagnosticDataCollectionEnabled;
                new DiagnosticLog(isEnabled: () => diagnosticEnabled)
                    .Error("Update replacement failed.", exception);
                StartupThemedDialog.Show(
                    "MuseRAM 更新失败",
                    exception.Message,
                    "确定",
                    SystemThemeService.IsLightTheme(),
                    error: true);
                Shutdown(1);
                return;
            }
        }

        _singleInstance = new SingleInstanceGuard(ProcessInstanceNames.InterfaceMutexName);
        if (!_singleInstance.IsPrimary) { Shutdown(); return; }
        try
        {
            var pipeIndex = Array.IndexOf(e.Args, "--pipe");
            var pipeName = pipeIndex >= 0 && pipeIndex + 1 < e.Args.Length
                ? e.Args[pipeIndex + 1] : MuseRAM.Engine.Protocol.NamedPipeEngineListener.CreatePipeName();
            var connection = await AppEngineConnection.ConnectInterfaceAsync(Dispatcher, pipeName);
            var connectedAt = Stopwatch.GetTimestamp();
            var mainWindow = new MainWindow(connection.Client, connection.Lifetime);
            mainWindow.SetInterfaceTiming(connectedAt, Stopwatch.GetTimestamp(), new(appResourcesAt,
                AppEngineConnection.PipeConnectedAt, connection.Client.HandshakeAt, connection.Client.FirstSnapshotAt));
            MainWindow = mainWindow;
            mainWindow.PresentInterface(InterfacePresentation.Startup(e.Args));
            await mainWindow.InitializeAsync();
            await connection.Client.InterfaceReadyAsync();
        }
        catch (Exception exception)
        {
            var settings = new LocalSettingsStore().Load();
            var text = UiTextCatalog.For(UiLanguageCatalog.FromCode(settings.LanguageCode));
            StartupThemedDialog.Show(text["EngineStartupFailureTitle"],
                text["EngineStartupFailureMessage"] + "\n" + exception.Message,
                text["DialogOk"], SystemThemeService.IsLightTheme(), error: true,
                family: ThemePalette.Parse(settings.ColorTheme));
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    internal void ReleaseInterfaceInstance()
    {
        _singleInstance?.Dispose();
        _singleInstance = null;
    }
}
