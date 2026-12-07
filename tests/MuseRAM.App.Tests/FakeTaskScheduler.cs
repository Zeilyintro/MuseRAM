using System.Runtime.InteropServices;
using MuseRAM.Engine;

namespace MuseRAM.App.Tests;

internal sealed class FakeTaskScheduler : ITaskFolder, IRegisteredTask, ITaskDefinition, IRegistrationInfo, ITriggerCollection, ITrigger, ITaskSettings, IPrincipal, IActionCollection, IAction, ITaskService, ILogonTrigger, IExecAction
{
    void ITaskDispatchSlots.GetTypeInfoCount() => throw new NotSupportedException();
    void ITaskDispatchSlots.GetTypeInfo() => throw new NotSupportedException();
    void ITaskDispatchSlots.GetIdsOfNames() => throw new NotSupportedException();
    void ITaskDispatchSlots.Invoke() => throw new NotSupportedException();
    internal List<string> Calls { get; } = new();
    internal Dictionary<string, object?> Values { get; } = new();
    internal int? MissingError;
    private void Call(string name, params object?[] args) => Calls.Add(name + "(" + string.Join(",", args.Select(a => a?.ToString() ?? "null")) + ")");
    void ITaskFolder.Reserved56() { Call("ITaskFolder.Reserved56"); }
    void ITaskFolder.Reserved64() { Call("ITaskFolder.Reserved64"); }
    void ITaskFolder.Reserved72() { Call("ITaskFolder.Reserved72"); }
    void ITaskFolder.Reserved80() { Call("ITaskFolder.Reserved80"); }
    void ITaskFolder.Reserved88() { Call("ITaskFolder.Reserved88"); }
    void ITaskFolder.Reserved96() { Call("ITaskFolder.Reserved96"); }
    IRegisteredTask ITaskFolder.GetTask(string path) { Call("ITaskFolder.GetTask" , path); if (MissingError is { } error) throw new COMException("missing", error); return this; }
    void ITaskFolder.Reserved112() { Call("ITaskFolder.Reserved112"); }
    void ITaskFolder.DeleteTask(string name, int flags) { Call("ITaskFolder.DeleteTask" , name, flags); if (MissingError is { } error) throw new COMException("missing", error); }
    void ITaskFolder.Reserved128() { Call("ITaskFolder.Reserved128"); }
    IRegisteredTask ITaskFolder.RegisterTaskDefinition(string path, ITaskDefinition definition, int flags, object userId, object? password, int logonType, object? sddl) { Call("ITaskFolder.RegisterTaskDefinition" , path, definition, flags, userId, password, logonType, sddl); return this; }
    void IRegisteredTask.Reserved56() { Call("IRegisteredTask.Reserved56"); }
    void IRegisteredTask.Reserved64() { Call("IRegisteredTask.Reserved64"); }
    void IRegisteredTask.Reserved72() { Call("IRegisteredTask.Reserved72"); }
    bool IRegisteredTask.GetEnabled() { Call("IRegisteredTask.Enabled.get"); return Values.TryGetValue("IRegisteredTask.Enabled", out var value) ? (bool)value! : true; }
    void IRegisteredTask.SetEnabled(bool value) { Call("IRegisteredTask.Enabled.set", value); Values["IRegisteredTask.Enabled"] = value; }
    void IRegisteredTask.Reserved96() { Call("IRegisteredTask.Reserved96"); }
    void IRegisteredTask.Reserved104() { Call("IRegisteredTask.Reserved104"); }
    void IRegisteredTask.Reserved112() { Call("IRegisteredTask.Reserved112"); }
    void IRegisteredTask.Reserved120() { Call("IRegisteredTask.Reserved120"); }
    void IRegisteredTask.Reserved128() { Call("IRegisteredTask.Reserved128"); }
    void IRegisteredTask.Reserved136() { Call("IRegisteredTask.Reserved136"); }
    void IRegisteredTask.Reserved144() { Call("IRegisteredTask.Reserved144"); }
    ITaskDefinition IRegisteredTask.GetDefinition() { Call("IRegisteredTask.Definition.get"); return this; }
    IRegistrationInfo ITaskDefinition.GetRegistrationInfo() { Call("ITaskDefinition.RegistrationInfo.get"); return this; }
    void ITaskDefinition.SetRegistrationInfo(IRegistrationInfo value) { Call("ITaskDefinition.RegistrationInfo.set", value); Values["ITaskDefinition.RegistrationInfo"] = value; }
    ITriggerCollection ITaskDefinition.GetTriggers() { Call("ITaskDefinition.Triggers.get"); return this; }
    void ITaskDefinition.SetTriggers(ITriggerCollection value) { Call("ITaskDefinition.Triggers.set", value); Values["ITaskDefinition.Triggers"] = value; }
    ITaskSettings ITaskDefinition.GetSettings() { Call("ITaskDefinition.Settings.get"); return this; }
    void ITaskDefinition.SetSettings(ITaskSettings value) { Call("ITaskDefinition.Settings.set", value); Values["ITaskDefinition.Settings"] = value; }
    void ITaskDefinition.Reserved104() { Call("ITaskDefinition.Reserved104"); }
    void ITaskDefinition.Reserved112() { Call("ITaskDefinition.Reserved112"); }
    IPrincipal ITaskDefinition.GetPrincipal() { Call("ITaskDefinition.Principal.get"); return this; }
    void ITaskDefinition.SetPrincipal(IPrincipal value) { Call("ITaskDefinition.Principal.set", value); Values["ITaskDefinition.Principal"] = value; }
    IActionCollection ITaskDefinition.GetActions() { Call("ITaskDefinition.Actions.get"); return this; }
    void ITaskDefinition.SetActions(IActionCollection value) { Call("ITaskDefinition.Actions.set", value); Values["ITaskDefinition.Actions"] = value; }
    string IRegistrationInfo.GetDescription() { Call("IRegistrationInfo.Description.get"); return Values.TryGetValue("IRegistrationInfo.Description", out var value) ? (string)value! : string.Empty; }
    void IRegistrationInfo.SetDescription(string value) { Call("IRegistrationInfo.Description.set", value); Values["IRegistrationInfo.Description"] = value; }
    void ITriggerCollection.Reserved56() { Call("ITriggerCollection.Reserved56"); }
    ITrigger ITriggerCollection.GetItem(int index) { Call("ITriggerCollection.GetItem" , index); return this; }
    void ITriggerCollection.Reserved72() { Call("ITriggerCollection.Reserved72"); }
    ITrigger ITriggerCollection.Create(int type) { Call("ITriggerCollection.Create" , type); return this; }
    int ITrigger.GetType() { Call("ITrigger.Type.get"); return Values.TryGetValue("ITrigger.Type", out var value) ? (int)value! : 9; }
    void ITaskSettings.Reserved56() { Call("ITaskSettings.Reserved56"); }
    void ITaskSettings.Reserved64() { Call("ITaskSettings.Reserved64"); }
    void ITaskSettings.Reserved72() { Call("ITaskSettings.Reserved72"); }
    void ITaskSettings.Reserved80() { Call("ITaskSettings.Reserved80"); }
    void ITaskSettings.Reserved88() { Call("ITaskSettings.Reserved88"); }
    void ITaskSettings.Reserved96() { Call("ITaskSettings.Reserved96"); }
    int ITaskSettings.GetMultipleInstances() { Call("ITaskSettings.MultipleInstances.get"); return Values.TryGetValue("ITaskSettings.MultipleInstances", out var value) ? (int)value! : 0; }
    void ITaskSettings.SetMultipleInstances(int value) { Call("ITaskSettings.MultipleInstances.set", value); Values["ITaskSettings.MultipleInstances"] = value; }
    bool ITaskSettings.GetStopIfGoingOnBatteries() { Call("ITaskSettings.StopIfGoingOnBatteries.get"); return Values.TryGetValue("ITaskSettings.StopIfGoingOnBatteries", out var value) ? (bool)value! : false; }
    void ITaskSettings.SetStopIfGoingOnBatteries(bool value) { Call("ITaskSettings.StopIfGoingOnBatteries.set", value); Values["ITaskSettings.StopIfGoingOnBatteries"] = value; }
    bool ITaskSettings.GetDisallowStartIfOnBatteries() { Call("ITaskSettings.DisallowStartIfOnBatteries.get"); return Values.TryGetValue("ITaskSettings.DisallowStartIfOnBatteries", out var value) ? (bool)value! : false; }
    void ITaskSettings.SetDisallowStartIfOnBatteries(bool value) { Call("ITaskSettings.DisallowStartIfOnBatteries.set", value); Values["ITaskSettings.DisallowStartIfOnBatteries"] = value; }
    void ITaskSettings.Reserved152() { Call("ITaskSettings.Reserved152"); }
    void ITaskSettings.Reserved160() { Call("ITaskSettings.Reserved160"); }
    bool ITaskSettings.GetStartWhenAvailable() { Call("ITaskSettings.StartWhenAvailable.get"); return Values.TryGetValue("ITaskSettings.StartWhenAvailable", out var value) ? (bool)value! : false; }
    void ITaskSettings.SetStartWhenAvailable(bool value) { Call("ITaskSettings.StartWhenAvailable.set", value); Values["ITaskSettings.StartWhenAvailable"] = value; }
    void ITaskSettings.Reserved184() { Call("ITaskSettings.Reserved184"); }
    void ITaskSettings.Reserved192() { Call("ITaskSettings.Reserved192"); }
    void ITaskSettings.Reserved200() { Call("ITaskSettings.Reserved200"); }
    void ITaskSettings.Reserved208() { Call("ITaskSettings.Reserved208"); }
    string ITaskSettings.GetExecutionTimeLimit() { Call("ITaskSettings.ExecutionTimeLimit.get"); return Values.TryGetValue("ITaskSettings.ExecutionTimeLimit", out var value) ? (string)value! : string.Empty; }
    void ITaskSettings.SetExecutionTimeLimit(string value) { Call("ITaskSettings.ExecutionTimeLimit.set", value); Values["ITaskSettings.ExecutionTimeLimit"] = value; }
    bool ITaskSettings.GetEnabled() { Call("ITaskSettings.Enabled.get"); return Values.TryGetValue("ITaskSettings.Enabled", out var value) ? (bool)value! : true; }
    void ITaskSettings.SetEnabled(bool value) { Call("ITaskSettings.Enabled.set", value); Values["ITaskSettings.Enabled"] = value; }
    void IPrincipal.Reserved56() { Call("IPrincipal.Reserved56"); }
    void IPrincipal.Reserved64() { Call("IPrincipal.Reserved64"); }
    void IPrincipal.Reserved72() { Call("IPrincipal.Reserved72"); }
    void IPrincipal.Reserved80() { Call("IPrincipal.Reserved80"); }
    string IPrincipal.GetUserId() { Call("IPrincipal.UserId.get"); return Values.TryGetValue("IPrincipal.UserId", out var value) ? (string)value! : string.Empty; }
    void IPrincipal.SetUserId(string value) { Call("IPrincipal.UserId.set", value); Values["IPrincipal.UserId"] = value; }
    int IPrincipal.GetLogonType() { Call("IPrincipal.LogonType.get"); return Values.TryGetValue("IPrincipal.LogonType", out var value) ? (int)value! : 0; }
    void IPrincipal.SetLogonType(int value) { Call("IPrincipal.LogonType.set", value); Values["IPrincipal.LogonType"] = value; }
    void IPrincipal.Reserved120() { Call("IPrincipal.Reserved120"); }
    void IPrincipal.Reserved128() { Call("IPrincipal.Reserved128"); }
    int IPrincipal.GetRunLevel() { Call("IPrincipal.RunLevel.get"); return Values.TryGetValue("IPrincipal.RunLevel", out var value) ? (int)value! : 0; }
    void IPrincipal.SetRunLevel(int value) { Call("IPrincipal.RunLevel.set", value); Values["IPrincipal.RunLevel"] = value; }
    void IActionCollection.Reserved56() { Call("IActionCollection.Reserved56"); }
    IAction IActionCollection.GetItem(int index) { Call("IActionCollection.GetItem" , index); return this; }
    void IActionCollection.Reserved72() { Call("IActionCollection.Reserved72"); }
    void IActionCollection.Reserved80() { Call("IActionCollection.Reserved80"); }
    void IActionCollection.Reserved88() { Call("IActionCollection.Reserved88"); }
    IAction IActionCollection.Create(int type) { Call("IActionCollection.Create" , type); return this; }
    ITaskFolder ITaskService.GetFolder(string path) { Call("ITaskService.GetFolder" , path); return this; }
    void ITaskService.Reserved64() { Call("ITaskService.Reserved64"); }
    ITaskDefinition ITaskService.NewTask(uint flags) { Call("ITaskService.NewTask" , flags); return this; }
    void ITaskService.Connect(object? serverName, object? user, object? domain, object? password) { Call("ITaskService.Connect" , serverName, user, domain, password); }
    int ILogonTrigger.GetType() { Call("ILogonTrigger.Type.get"); return Values.TryGetValue("ILogonTrigger.Type", out var value) ? (int)value! : 9; }
    void ILogonTrigger.Reserved64() { Call("ILogonTrigger.Reserved64"); }
    void ILogonTrigger.Reserved72() { Call("ILogonTrigger.Reserved72"); }
    void ILogonTrigger.Reserved80() { Call("ILogonTrigger.Reserved80"); }
    void ILogonTrigger.Reserved88() { Call("ILogonTrigger.Reserved88"); }
    void ILogonTrigger.Reserved96() { Call("ILogonTrigger.Reserved96"); }
    void ILogonTrigger.Reserved104() { Call("ILogonTrigger.Reserved104"); }
    void ILogonTrigger.Reserved112() { Call("ILogonTrigger.Reserved112"); }
    void ILogonTrigger.Reserved120() { Call("ILogonTrigger.Reserved120"); }
    void ILogonTrigger.Reserved128() { Call("ILogonTrigger.Reserved128"); }
    void ILogonTrigger.Reserved136() { Call("ILogonTrigger.Reserved136"); }
    void ILogonTrigger.Reserved144() { Call("ILogonTrigger.Reserved144"); }
    void ILogonTrigger.Reserved152() { Call("ILogonTrigger.Reserved152"); }
    void ILogonTrigger.Reserved160() { Call("ILogonTrigger.Reserved160"); }
    void ILogonTrigger.Reserved168() { Call("ILogonTrigger.Reserved168"); }
    string ILogonTrigger.GetUserId() { Call("ILogonTrigger.UserId.get"); return Values.TryGetValue("ILogonTrigger.UserId", out var value) ? (string)value! : string.Empty; }
    void ILogonTrigger.SetUserId(string value) { Call("ILogonTrigger.UserId.set", value); Values["ILogonTrigger.UserId"] = value; }
    void IExecAction.Reserved56() { Call("IExecAction.Reserved56"); }
    void IExecAction.Reserved64() { Call("IExecAction.Reserved64"); }
    void IExecAction.Reserved72() { Call("IExecAction.Reserved72"); }
    string IExecAction.GetPath() { Call("IExecAction.Path.get"); return Values.TryGetValue("IExecAction.Path", out var value) ? (string)value! : string.Empty; }
    void IExecAction.SetPath(string value) { Call("IExecAction.Path.set", value); Values["IExecAction.Path"] = value; }
    string IExecAction.GetArguments() { Call("IExecAction.Arguments.get"); return Values.TryGetValue("IExecAction.Arguments", out var value) ? (string)value! : string.Empty; }
    void IExecAction.SetArguments(string value) { Call("IExecAction.Arguments.set", value); Values["IExecAction.Arguments"] = value; }
    string IExecAction.GetWorkingDirectory() { Call("IExecAction.WorkingDirectory.get"); return Values.TryGetValue("IExecAction.WorkingDirectory", out var value) ? (string)value! : string.Empty; }
    void IExecAction.SetWorkingDirectory(string value) { Call("IExecAction.WorkingDirectory.set", value); Values["IExecAction.WorkingDirectory"] = value; }
}
