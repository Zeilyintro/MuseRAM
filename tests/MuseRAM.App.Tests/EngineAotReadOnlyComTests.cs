using System.Runtime.InteropServices;
using System.Security.Principal;
using MuseRAM.Core;
using Xunit.Abstractions;

namespace MuseRAM.App.Tests;

// Opt in explicitly on an interactive Windows machine. Never registers/deletes tasks,
// activates MuseRAM, plays audio, or changes a window's desktop.
public sealed class LocalComFactAttribute : FactAttribute
{
    public LocalComFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("MUSERAM_READONLY_COM") != "1")
            Skip = "Local read-only COM comparison; set MUSERAM_READONLY_COM=1 outside the sandbox.";
    }
}

public sealed class EngineAotReadOnlyComTests(ITestOutputHelper output)
{
    [LocalComFact, Trait("Category", "LocalReadOnlyCom")]
    public void TaskSchedulerPropertiesAndValidationMatchOnStaAndMta()
    {
        OnApartment(ApartmentState.STA, CompareTask);
        OnApartment(ApartmentState.MTA, CompareTask);
    }

    private static void CompareTask()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var spec = StartupLaunchPolicy.CreateTaskSpec(Environment.ProcessPath!, identity.User!.Value);
        // The expected path is intentionally the test host. Both validation paths must
        // nevertheless read the real MuseRAM task and reach the same decision.
        Assert.Equal(AotBaseline.OriginalStartupRegistration.IsTaskCurrent(spec), StartupRegistration.IsTaskCurrent(spec));
        using var apartment = new NativeCom.Apartment();
        using var scope = new NativeComScope();
        AotBaseline.ITaskService? oldService = null;
        var oldObjects = new List<object>();
        try
        {
            oldService = (AotBaseline.ITaskService)Activator.CreateInstance(Type.GetTypeFromCLSID(new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD"))!)!;
            oldService.Connect();
            var oldFolder = oldService.GetFolder("\\"); oldObjects.Add(oldFolder);
            var service = scope.Own(NativeCom.Create<ITaskService>(new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD"), typeof(ITaskService).GUID));
            service.Connect();
            var folder = scope.Own(service.GetFolder("\\"));
            AotBaseline.IRegisteredTask? oldTask = null;
            IRegisteredTask? task = null;
            var oldError = Record.Exception(() => oldTask = oldFolder.GetTask("MuseRAM"));
            var newError = Record.Exception(() => task = folder.GetTask("MuseRAM"));
            Assert.Equal(oldError?.HResult, newError?.HResult);
            if (oldError is not null)
            {
                Assert.Equal(unchecked((int)0x80070002), oldError.HResult);
                return;
            }
            oldObjects.Add(oldTask!); scope.Own(task!);
            var oldDefinition = oldTask!.Definition; oldObjects.Add(oldDefinition);
            var definition = scope.Own(task!.GetDefinition());
            Assert.Equal(oldTask.Enabled, task.GetEnabled());
            var oldActions = oldDefinition.Actions; oldObjects.Add(oldActions);
            var oldAction = (AotBaseline.IExecAction)oldActions.GetItem(1); oldObjects.Add(oldAction);
            var action = (IExecAction)scope.Own(scope.Own(definition.GetActions()).GetItem(1));
            Assert.Equal(oldAction.Path, action.GetPath());
            Assert.Equal(oldAction.Arguments, action.GetArguments());
            Assert.Equal(oldAction.WorkingDirectory, action.GetWorkingDirectory());
            var oldPrincipal = oldDefinition.Principal; oldObjects.Add(oldPrincipal);
            var principal = scope.Own(definition.GetPrincipal());
            Assert.Equal(oldPrincipal.UserId, principal.GetUserId());
            Assert.Equal(oldPrincipal.LogonType, principal.GetLogonType());
            Assert.Equal(oldPrincipal.RunLevel, principal.GetRunLevel());
            var oldTriggers = oldDefinition.Triggers; oldObjects.Add(oldTriggers);
            var oldTrigger = (AotBaseline.ILogonTrigger)oldTriggers.GetItem(1); oldObjects.Add(oldTrigger);
            var trigger = (ILogonTrigger)scope.Own(scope.Own(definition.GetTriggers()).GetItem(1));
            Assert.Equal(oldTrigger.Type, trigger.GetType());
            Assert.Equal(oldTrigger.UserId, trigger.GetUserId());
            // Properties are the application's complete read/check contract. No write API used.
            var oldSettings = oldDefinition.Settings; oldObjects.Add(oldSettings);
            var settings = scope.Own(definition.GetSettings());
            Assert.Equal(oldSettings.Enabled, settings.GetEnabled());
            Assert.Equal(oldSettings.StartWhenAvailable, settings.GetStartWhenAvailable());
            Assert.Equal(oldSettings.DisallowStartIfOnBatteries, settings.GetDisallowStartIfOnBatteries());
            Assert.Equal(oldSettings.StopIfGoingOnBatteries, settings.GetStopIfGoingOnBatteries());
            Assert.Equal(oldSettings.ExecutionTimeLimit, settings.GetExecutionTimeLimit());
            Assert.Equal(oldSettings.MultipleInstances, settings.GetMultipleInstances());
            var oldInfo = oldDefinition.RegistrationInfo; oldObjects.Add(oldInfo);
            Assert.Equal(oldInfo.Description, scope.Own(definition.GetRegistrationInfo()).GetDescription());
        }
        finally
        {
            for (var i = oldObjects.Count - 1; i >= 0; i--)
                if (Marshal.IsComObject(oldObjects[i])) Marshal.FinalReleaseComObject(oldObjects[i]);
            if (oldService is not null) Marshal.FinalReleaseComObject(oldService);
        }
    }

    [LocalComFact, Trait("Category", "LocalReadOnlyCom")]
    public void AudioProcessesMatchWithOneRetryOnStaAndMta()
    {
        OnApartment(ApartmentState.STA, CompareAudio);
        OnApartment(ApartmentState.MTA, CompareAudio);
    }

    private static void CompareAudio()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var old = AotBaseline.AudioSessionProbe.ActiveProcessIds();
            var current = AudioSessionProbe.ActiveProcessIds();
            // Two nulls would conceal a broken COM query, so require a real query.
            Assert.NotNull(old); Assert.NotNull(current);
            if (old.SetEquals(current)) return;
        }
        Assert.Fail("WASAPI process sets differed after one retry.");
    }

    [LocalComFact, Trait("Category", "LocalReadOnlyCom")]
    public void ForegroundAndHiddenWindowDesktopChecksMatch()
    {
        OnApartment(ApartmentState.STA, () =>
        {
            using var old = AotBaseline.VirtualDesktopWindowQuery.TryCreate();
            using var current = VirtualDesktopWindowQuery.TryCreate();
            Assert.NotNull(old); Assert.NotNull(current);
            var foreground = GetForegroundWindow();
            Assert.NotEqual(0, foreground);
            var hidden = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, 0, 0, 0, 0);
            Assert.NotEqual(0, hidden);
            try
            {
                foreach (var window in new[] { foreground, hidden })
                {
                    var expected = old.IsOnCurrentDesktopOrUnknown(window);
                    var actual = current.IsOnCurrentDesktopOrUnknown(window);
                    output.WriteLine($"window={window}, legacy={expected}, generated={actual}");
                    Assert.Equal(expected, actual);
                }
            }
            finally { Assert.True(DestroyWindow(hidden)); }
        });
    }

    private static void OnApartment(ApartmentState apartment, Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { failure = ex; } });
        thread.SetApartmentState(apartment);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Read-only COM query timed out.");
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint window);
}
