using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MuseRAM.App;
using MuseRAM.Engine.Protocol;

namespace MuseRAM.App.Tests;

public sealed class C2cTests
{
    private static string Source(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Theory]
    [InlineData("zh-CN", "en")]
    [InlineData("en", "zh-CN")]
    public void LanguageIsPopulatedDetachedAndPublishedOnceForEveryRealChange(string first, string second)
    {
        Sta(() =>
        {
            var owner = new ResourceDictionary();
            var notifications = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
            ((System.Collections.Specialized.INotifyCollectionChanged)owner.MergedDictionaries).CollectionChanged +=
                (_, e) => notifications.Add(e.Action);
            var attachedWrites = 0;
            var detachedWrites = 0;
            var resources = new UiLanguageResources { EntryWritten = attached =>
                { if (attached) attachedWrites++; else detachedWrites++; } };
            var initial = UiLanguageCatalog.FromCode(first);
            var changed = UiLanguageCatalog.FromCode(second);
            resources.Apply(owner, initial);
            Assert.Equal(1, resources.PublicationCount);
            Assert.Equal(UiTextCatalog.For(initial).Count, detachedWrites);
            // Independent main/panel consumers share the application-level owner.
            var main = new TextBlock();
            var panel = new TextBlock();
            main.Resources.MergedDictionaries.Add(owner);
            panel.Resources.MergedDictionaries.Add(owner);
            main.SetResourceReference(TextBlock.TextProperty, "TrayOpen");
            panel.SetResourceReference(TextBlock.TextProperty, "TrayOpen");
            Assert.Equal(UiTextCatalog.For(initial)["TrayOpen"], panel.Text);
            resources.Apply(owner, initial); // ApplyLanguage during construction does no resource writes.
            Assert.Equal(UiTextCatalog.For(initial).Count, detachedWrites);
            Assert.Equal(1, resources.PublicationCount);
            var old = owner.MergedDictionaries[0];
            resources.Apply(owner, changed);
            Assert.Equal(0, attachedWrites);
            Assert.Equal(2, resources.PublicationCount);
            Assert.Equal(new[] { System.Collections.Specialized.NotifyCollectionChangedAction.Add,
                System.Collections.Specialized.NotifyCollectionChangedAction.Replace }, notifications);
            Assert.Single(owner.MergedDictionaries);
            Assert.NotSame(old, owner.MergedDictionaries[0]);
            // Full catalog equality, not only the visible controls.
            foreach (var pair in UiTextCatalog.For(changed)) Assert.Equal(pair.Value, owner[pair.Key]);
            Assert.Equal(UiTextCatalog.For(changed)["TrayOpen"], main.Text);
            Assert.Equal(main.Text, panel.Text);
            foreach (var key in new[] { "AppTitle", "Settings", "RuntimeSampling", "TrayExit", "KeepInterfaceKeep" })
                Assert.Equal(UiTextCatalog.For(changed)[key], owner[key]);
        });
    }

    [Fact]
    public void ProductionConstructorInstallsLanguageBeforeXamlAndDoesNotRefreshHistoryTwice()
    {
        var code = Source("MainWindow.xaml.cs");
        var ctor = code[code.IndexOf("internal MainWindow(", StringComparison.Ordinal)..code.IndexOf("internal bool StartsHidden", StringComparison.Ordinal)];
        Assert.True(ctor.IndexOf("_languageResources.Apply", StringComparison.Ordinal) < ctor.IndexOf("InitializeComponent();", StringComparison.Ordinal));
        Assert.DoesNotContain("RefreshActivityHistory();", ctor);
        Assert.Contains("_languageResources.Apply(SharedResources, language);", code);
        Assert.DoesNotContain("SharedResources[pair.Key] = pair.Value", code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(7)]
    public void OldSettingsDefaultToReleaseAndTrueSurvivesStoreAndClone(int version)
    {
        Assert.False(new LocalSettings().KeepInterfaceProcessWhenClosed);
        var path = Path.Combine(AppContext.BaseDirectory, "c2c-settings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { SettingsVersion = version, TrayClickOpensMainWindow = true }));
            var store = new LocalSettingsStore(path);
            var load = store.LoadWithStatus();
            Assert.Null(load.ErrorMessage);
            Assert.Equal(version < SettingsSchema.CurrentVersion, load.Migrated);
            Assert.False(load.Settings.KeepInterfaceProcessWhenClosed);
            Assert.True(load.Settings.TrayClickOpensMainWindow);
            load.Settings.KeepInterfaceProcessWhenClosed = true;
            Assert.True(load.Settings.DeepClone().KeepInterfaceProcessWhenClosed);
            store.Save(load.Settings);
            Assert.True(store.Load().KeepInterfaceProcessWhenClosed);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void KeepInterfaceIsClassifiedInGeneralAndProtocolSettingsRoundTrip()
    {
        var field = Assert.Single(SyncCatalog.Fields.Where(f => f.PropertyName == nameof(LocalSettings.KeepInterfaceProcessWhenClosed)));
        Assert.Equal(SyncCategory.General, field.Category);
        var settings = new LocalSettings { KeepInterfaceProcessWhenClosed = true };
        var folders = new KnownFolderMap(new Dictionary<string, string>());
        var captured = SyncItems.Capture(settings, new SyncState(), DateTimeOffset.UtcNow, folders);
        var plan = SyncMerge.Plan(Array.Empty<SyncItem>(), captured.Items, SyncMergeMode.ImportFile);
        var applied = SyncMerge.Apply(new LocalSettings(), plan, folders);
        Assert.True(applied.KeepInterfaceProcessWhenClosed);
        var encoded = EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Response,
            Response = new(EngineResponseStatus.Success, SettingsResult: new(SettingsResultCode.Success, 1,
                Settings: new LocalSettings { KeepInterfaceProcessWhenClosed = true })) });
        Assert.True(EngineMessageCodec.Decode(encoded, out _).Message!.Response!.SettingsResult!.Settings!.KeepInterfaceProcessWhenClosed);
    }

    [Theory]
    [InlineData(false, false, false, true, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, true, false, true, false)]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    public void MainAndPanelUseOneExitGuard(bool main, bool panel, bool changing, bool keep, bool exit) =>
        Assert.Equal(exit, InterfacePresentation.ShouldExit(main, panel, changing, keep));

    [Fact]
    public void MainCloseUsesHideAndKeepToReleaseExitsOnlyWhenBothHidden()
    {
        var main = true;
        var exits = 0;
        var keep = true;
        void Check() { if (InterfacePresentation.ShouldExit(main, false, false, keep)) exits++; }
        InterfaceEngineLifetime.Close(CloseButtonBehavior.MinimizeToTray, () => { main = false; Check(); }, () => throw new Exception());
        Assert.Equal(0, exits);
        keep = false;
        Check();
        Assert.Equal(1, exits);
        var source = Source("MainWindow.EngineClient.cs");
        Assert.Contains("kept && !_settings.KeepInterfaceProcessWhenClosed", source);
        Assert.Contains("Dispatcher.BeginInvoke(ExitInterfaceIfHidden)", source);
        Assert.Contains("_settings.KeepInterfaceProcessWhenClosed", Source("MainWindow.InterfacePresentation.cs"));
        Assert.Contains("ExitInterfaceIfHidden();", Source("MainWindow.Tray.cs"));
    }

    [Fact]
    public void RetainedHiddenTrimIsFiveSecondsOncePerHideAndShowingCancels()
    {
        var policy = new InterfaceRetention();
        var schedules = new List<TimeSpan>();
        var cancelled = 0;
        void Update(bool visible, bool changing = false, bool keep = true) =>
            policy.Update(visible, changing, keep, schedules.Add, () => cancelled++);
        Update(false, keep: false);
        Update(false, changing: true);
        Assert.Empty(schedules);
        Update(false);
        Update(false);
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(schedules));
        Update(true);
        Assert.Equal(1, cancelled);
        Update(false);
        Assert.Equal(2, schedules.Count);
        var activity = Source("MainWindow.InterfacePresentation.cs");
        Assert.Contains("_memoryTimer.Stop();", activity);
        Assert.Contains("_actionCountdownTimer.Stop();", activity);
        Assert.Contains("StopResponsivenessMonitoring();", activity);
        Assert.Contains("SelfMemoryTrim.Run(_diagnosticLog);", Source("MainWindow.SelfTrim.cs"));
        Assert.Equal(new ProcessSubscription(), MainWindow.ProcessSubscriptionForPage(false, "OverviewPage", "Activity"));
    }

    [Fact]
    public void EngineHiddenReportArmsFiveSecondTrimAndShowingCancelsItEvenWhileConnected()
    {
        using var fixture = new EnginePipeTests.Fixture(false);
        using var composition = new EngineRoleHost(fixture.Context, fixture.Role, false);
        using var client = fixture.Client();
        fixture.Context.Wait(client.ConnectAsync(buildId: "build"));
        var timer = typeof(EngineRoleHost).GetField("_trimTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(composition)!;
        bool Enabled() => (bool)timer.GetType().GetProperty("Enabled")!.GetValue(timer)!;
        fixture.Context.Wait(client.SetWindowVisibleAsync(false));
        Assert.Equal(5000, timer.GetType().GetProperty("Interval")!.GetValue(timer));
        Assert.True(Enabled());
        Assert.True(fixture.Role.HasInterface);
        fixture.Context.Wait(client.SetProcessSubscriptionAsync(new(true, true, true)));
        fixture.Context.Wait(client.SetProcessSubscriptionAsync(new()));
        var built = fixture.Server!.ProcessSnapshotsBuilt;
        fixture.Host.NotifyCoreSnapshot(EngineSnapshotReason.Observation);
        fixture.Context.Drain();
        Assert.Equal(built, fixture.Server.ProcessSnapshotsBuilt);
        var trims = 0;
        var lease = fixture.Role.Runtime.AcquireBusyLease("test", TimeSpan.FromMinutes(1));
        composition.TrimIfIdle(() => trims++);
        Assert.Equal(0, trims);
        Assert.True(Enabled());
        fixture.Context.Wait(fixture.Role.Runtime.ReleaseBusyLeaseAsync(lease.LeaseId!));
        composition.TrimIfIdle(() => trims++);
        Assert.Equal(1, trims);
        Assert.False(Enabled());
        fixture.Context.Wait(client.SetWindowVisibleAsync(false));
        Assert.False(Enabled()); // repeated reports do not rearm a completed one-shot
        fixture.Context.Wait(client.SetWindowVisibleAsync(true));
        Assert.False(Enabled());
        composition.TrimIfIdle(() => trims++);
        Assert.Equal(1, trims);
        fixture.Context.Wait(client.SetWindowVisibleAsync(false));
        Assert.True(Enabled());
        fixture.Context.Wait(client.SetWindowVisibleAsync(true));
        Assert.False(Enabled());
        client.EventReceived += e => { if (e.Code == EngineEventKind.ConnectionClosing) client.Dispose(); };
        fixture.Context.Wait(composition.RequestExitAsync());
    }

    [Fact]
    public void FullTimingFormatIsInvariantNonnegativeAndWarmSegmentsAreZero()
    {
        var tick = Stopwatch.Frequency / 1000;
        var request = new InterfaceOpenRequest(1, "Menu", false, 100 * tick);
        var report = new InterfaceOpenReport(1, 150 * tick, 180 * tick, 200 * tick, 110 * tick,
            new(10 * tick, 2 * tick, 3 * tick, 15 * tick), new(120 * tick, 130 * tick, 140 * tick, 145 * tick));
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var timing = new InterfaceOpenTiming(request, true, 110 * tick);
            var line = timing.Format(report);
            Assert.EndsWith("construct: xaml 10.000 ms, language 2.000 ms, theme 3.000 ms, rest 15.000 ms; startup: app resources 10.000 ms, pipe 10.000 ms, handshake 10.000 ms, snapshot 5.000 ms.", line);
            Assert.Contains("cold=true, process start 10.000 ms, connected 50.000 ms, window created 80.000 ms, first frame 100.000 ms, total 100.000 ms.", line);
            Assert.Throws<ArgumentException>(() => timing.Format(report with { Construction = report.Construction! with { LanguageTicks = -1 } }));
            Assert.Throws<ArgumentException>(() => timing.Format(report with { Startup = report.Startup! with { PipeConnectedAt = 119 * tick } }));
            var roundTrip = EngineMessageCodec.Decode(EngineMessageCodec.Encode(new() { Kind = EngineMessageKind.Request,
                Request = new(EngineRequestKind.InterfaceOpened, InterfaceOpen: report) }), out _).Message!.Request!.InterfaceOpen;
            Assert.Equal(report, roundTrip);
            var warm = new InterfaceOpenTiming(request, false, 101 * tick).Format(report);
            Assert.Contains("cold=false", warm);
            Assert.EndsWith("construct: xaml 0.000 ms, language 0.000 ms, theme 0.000 ms, rest 0.000 ms; startup: app resources 0.000 ms, pipe 0.000 ms, handshake 0.000 ms, snapshot 0.000 ms.", warm);
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    private static void Sta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception e) { failure = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
