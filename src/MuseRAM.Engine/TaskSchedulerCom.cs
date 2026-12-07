using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace MuseRAM.Engine;

// Generated COM supplies IUnknown slots 0..2. IDispatch slots 3..6 are never
// invoked; these four placeholders preserve the dual-interface ABI (first method at 56 on x64).
[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface ITaskDispatchSlots
{
    void GetTypeInfoCount();
    void GetTypeInfo();
    void GetIdsOfNames();
    void Invoke();
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("8cfac062-a080-4c15-9a88-aa7c2af80dfc")]
internal partial interface ITaskFolder : ITaskDispatchSlots
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    void Reserved88();
    void Reserved96();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IRegisteredTask>))]
    IRegisteredTask GetTask([MarshalAs(UnmanagedType.BStr)] string path);
    void Reserved112();
    void DeleteTask([MarshalAs(UnmanagedType.BStr)] string name, int flags);
    void Reserved128();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IRegisteredTask>))]
    IRegisteredTask RegisterTaskDefinition([MarshalAs(UnmanagedType.BStr)] string path, ITaskDefinition definition, int flags, [MarshalUsing(typeof(TaskVariantMarshaller))] object userId, [MarshalUsing(typeof(TaskVariantMarshaller))] object? password, int logonType, [MarshalUsing(typeof(TaskVariantMarshaller))] object? sddl);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("9c86f320-dee3-4dd1-b972-a303f26b061e")]
internal partial interface IRegisteredTask : ITaskDispatchSlots
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    [return: MarshalAs(UnmanagedType.VariantBool)]
    bool GetEnabled();
    void SetEnabled([MarshalAs(UnmanagedType.VariantBool)] bool value);
    void Reserved96();
    void Reserved104();
    void Reserved112();
    void Reserved120();
    void Reserved128();
    void Reserved136();
    void Reserved144();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskDefinition>))]
    ITaskDefinition GetDefinition();
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("f5bc8fc5-536d-4f77-b852-fbc1356fdeb6")]
internal partial interface ITaskDefinition : ITaskDispatchSlots
{
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IRegistrationInfo>))]
    IRegistrationInfo GetRegistrationInfo();
    void SetRegistrationInfo(IRegistrationInfo value);
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITriggerCollection>))]
    ITriggerCollection GetTriggers();
    void SetTriggers(ITriggerCollection value);
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskSettings>))]
    ITaskSettings GetSettings();
    void SetSettings(ITaskSettings value);
    void Reserved104();
    void Reserved112();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IPrincipal>))]
    IPrincipal GetPrincipal();
    void SetPrincipal(IPrincipal value);
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IActionCollection>))]
    IActionCollection GetActions();
    void SetActions(IActionCollection value);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("416d8b73-cb41-4ea1-805c-9be9a5ac4a74")]
internal partial interface IRegistrationInfo : ITaskDispatchSlots
{
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetDescription();
    void SetDescription([MarshalAs(UnmanagedType.BStr)] string value);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("85df5081-1b24-4f32-878a-d9d14df4cb77")]
internal partial interface ITriggerCollection : ITaskDispatchSlots
{
    void Reserved56();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITrigger>))]
    ITrigger GetItem(int index);
    void Reserved72();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITrigger>))]
    ITrigger Create(int type);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("09941815-ea89-4b5b-89e0-2a773801fac3")]
internal partial interface ITrigger : ITaskDispatchSlots
{
    int GetType();
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("8fd4711d-2d02-4c8c-87e3-eff699de127e")]
internal partial interface ITaskSettings : ITaskDispatchSlots
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    void Reserved88();
    void Reserved96();
    int GetMultipleInstances();
    void SetMultipleInstances(int value);
    [return: MarshalAs(UnmanagedType.VariantBool)]
    bool GetStopIfGoingOnBatteries();
    void SetStopIfGoingOnBatteries([MarshalAs(UnmanagedType.VariantBool)] bool value);
    [return: MarshalAs(UnmanagedType.VariantBool)]
    bool GetDisallowStartIfOnBatteries();
    void SetDisallowStartIfOnBatteries([MarshalAs(UnmanagedType.VariantBool)] bool value);
    void Reserved152();
    void Reserved160();
    [return: MarshalAs(UnmanagedType.VariantBool)]
    bool GetStartWhenAvailable();
    void SetStartWhenAvailable([MarshalAs(UnmanagedType.VariantBool)] bool value);
    void Reserved184();
    void Reserved192();
    void Reserved200();
    void Reserved208();
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetExecutionTimeLimit();
    void SetExecutionTimeLimit([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.VariantBool)]
    bool GetEnabled();
    void SetEnabled([MarshalAs(UnmanagedType.VariantBool)] bool value);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("d98d51e5-c9b4-496a-a9c1-18980261cf0f")]
internal partial interface IPrincipal : ITaskDispatchSlots
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetUserId();
    void SetUserId([MarshalAs(UnmanagedType.BStr)] string value);
    int GetLogonType();
    void SetLogonType(int value);
    void Reserved120();
    void Reserved128();
    int GetRunLevel();
    void SetRunLevel(int value);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("02820e19-7b98-4ed2-b2e8-fdccceff619b")]
internal partial interface IActionCollection : ITaskDispatchSlots
{
    void Reserved56();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAction>))]
    IAction GetItem(int index);
    void Reserved72();
    void Reserved80();
    void Reserved88();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAction>))]
    IAction Create(int type);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("bae54997-48b1-4cbe-9965-d6be263ebea4")]
internal partial interface IAction : ITaskDispatchSlots
{
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("2faba4c7-4da9-4013-9697-20cc3fd40f85")]
internal partial interface ITaskService : ITaskDispatchSlots
{
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskFolder>))]
    ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);
    void Reserved64();
    [return: MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskDefinition>))]
    ITaskDefinition NewTask(uint flags);
    void Connect([Optional, MarshalUsing(typeof(TaskVariantMarshaller))] object? serverName, [Optional, MarshalUsing(typeof(TaskVariantMarshaller))] object? user, [Optional, MarshalUsing(typeof(TaskVariantMarshaller))] object? domain, [Optional, MarshalUsing(typeof(TaskVariantMarshaller))] object? password);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("72dade38-fae4-4b3e-baf4-5d009af02b1c")]
internal partial interface ILogonTrigger : ITaskDispatchSlots
{
    int GetType();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    void Reserved88();
    void Reserved96();
    void Reserved104();
    void Reserved112();
    void Reserved120();
    void Reserved128();
    void Reserved136();
    void Reserved144();
    void Reserved152();
    void Reserved160();
    void Reserved168();
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetUserId();
    void SetUserId([MarshalAs(UnmanagedType.BStr)] string value);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("4c3d624d-fd6b-49a3-b9b7-09cb3cd3f047")]
internal partial interface IExecAction : ITaskDispatchSlots
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetPath();
    void SetPath([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetArguments();
    void SetArguments([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.BStr)]
    string GetWorkingDirectory();
    void SetWorkingDirectory([MarshalAs(UnmanagedType.BStr)] string value);
}
