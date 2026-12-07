using System.Runtime.InteropServices;

namespace MuseRAM.App.Tests;

public sealed class TaskSchedulerInteropTests
{
    [Fact]
    public void RegistrationAndValidationUseOriginalParametersInOrder()
    {
        var fake = new FakeTaskScheduler();
        var spec = StartupLaunchPolicy.CreateTaskSpec(@"C:\Apps\MuseRAM.exe", "S-1-5-21-123");
        StartupRegistration.RegisterTask(spec, () => fake);
        Assert.Equal(new[]
        {
            "ITaskService.Connect(System.Reflection.Missing,System.Reflection.Missing,System.Reflection.Missing,System.Reflection.Missing)",
            "ITaskService.GetFolder(\\)", "ITaskService.NewTask(0)",
            "ITaskDefinition.RegistrationInfo.get()",
            "IRegistrationInfo.Description.set(Start MuseRAM in the notification area when this user signs in.)",
            "ITaskDefinition.Principal.get()", "IPrincipal.UserId.set(S-1-5-21-123)",
            "ITaskDefinition.Principal.get()", "IPrincipal.LogonType.set(3)",
            "ITaskDefinition.Principal.get()", "IPrincipal.RunLevel.set(1)",
            "ITaskDefinition.Settings.get()", "ITaskSettings.Enabled.set(True)",
            "ITaskDefinition.Settings.get()", "ITaskSettings.StartWhenAvailable.set(True)",
            "ITaskDefinition.Settings.get()", "ITaskSettings.DisallowStartIfOnBatteries.set(False)",
            "ITaskDefinition.Settings.get()", "ITaskSettings.StopIfGoingOnBatteries.set(False)",
            "ITaskDefinition.Settings.get()", "ITaskSettings.ExecutionTimeLimit.set(PT0S)",
            "ITaskDefinition.Settings.get()", "ITaskSettings.MultipleInstances.set(2)",
            "ITaskDefinition.Triggers.get()", "ITriggerCollection.Create(9)",
            "ILogonTrigger.UserId.set(S-1-5-21-123)",
            "ITaskDefinition.Actions.get()", "IActionCollection.Create(0)",
            @"IExecAction.Path.set(C:\Apps\MuseRAM.exe)", "IExecAction.Arguments.set(--background)",
            @"IExecAction.WorkingDirectory.set(C:\Apps)",
            "ITaskFolder.RegisterTaskDefinition(MuseRAM,MuseRAM.App.Tests.FakeTaskScheduler,6,S-1-5-21-123,null,3,null)"
        }, fake.Calls);
        fake.Calls.Clear();
        Assert.True(StartupRegistration.IsTaskCurrent(spec, () => fake));
        Assert.Equal(new[]
        {
            "ITaskService.Connect(System.Reflection.Missing,System.Reflection.Missing,System.Reflection.Missing,System.Reflection.Missing)",
            "ITaskService.GetFolder(\\)", "ITaskFolder.GetTask(MuseRAM)",
            "IRegisteredTask.Definition.get()", "ITaskDefinition.Actions.get()", "IActionCollection.GetItem(1)",
            "ITaskDefinition.Triggers.get()", "ITriggerCollection.GetItem(1)", "IRegisteredTask.Enabled.get()",
            "IExecAction.Path.get()", "IExecAction.Arguments.get()", "IExecAction.WorkingDirectory.get()",
            "ITaskDefinition.Principal.get()", "IPrincipal.UserId.get()",
            "ITaskDefinition.Principal.get()", "IPrincipal.LogonType.get()",
            "ITaskDefinition.Principal.get()", "IPrincipal.RunLevel.get()", "ITrigger.Type.get()", "ILogonTrigger.UserId.get()"
        }, fake.Calls);
        fake.Values["IExecAction.Arguments"] = "--different";
        Assert.False(StartupRegistration.IsTaskCurrent(spec, () => fake));
    }

    [Fact]
    public void MissingTaskAndOtherErrorsRetainOriginalSemantics()
    {
        var fake = new FakeTaskScheduler { MissingError = unchecked((int)0x80070002) };
        var spec = StartupLaunchPolicy.CreateTaskSpec(@"C:\Apps\MuseRAM.exe", "S-1-5-21-123");
        Assert.False(StartupRegistration.IsTaskCurrent(spec, () => fake));
        StartupRegistration.DeleteTask(() => fake);
        Assert.Equal("ITaskFolder.DeleteTask(MuseRAM,0)", fake.Calls.Last());
        fake.MissingError = unchecked((int)0x80070005);
        Assert.Throws<COMException>(() => StartupRegistration.IsTaskCurrent(spec, () => fake));
        Assert.Throws<COMException>(() => StartupRegistration.DeleteTask(() => fake));
    }
}
