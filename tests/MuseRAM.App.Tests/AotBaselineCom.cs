using System.Runtime.InteropServices;

namespace MuseRAM.App.Tests.AotBaseline;

// Windows taskschd.dll type library, dual interfaces in native vtable order.
// Unused slots are deliberately retained. See TestResults/EngineMemory3/taskschd-typelib.txt.
// ComImport uses the built-in COM marshaler for VARIANT optional parameters.

[ComImport, Guid("8cfac062-a080-4c15-9a88-aa7c2af80dfc"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITaskFolder
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    void Reserved88();
    void Reserved96();
    [DispId(7)]
    IRegisteredTask GetTask([MarshalAs(UnmanagedType.BStr)] string path);
    void Reserved112();
    [DispId(9)]
    void DeleteTask([MarshalAs(UnmanagedType.BStr)] string name, int flags);
    void Reserved128();
    [DispId(11)]
    IRegisteredTask RegisterTaskDefinition([MarshalAs(UnmanagedType.BStr)] string path, ITaskDefinition definition, int flags, [MarshalAs(UnmanagedType.Struct)] object userId, [MarshalAs(UnmanagedType.Struct)] object? password, int logonType, [MarshalAs(UnmanagedType.Struct)] object? sddl);
}

[ComImport, Guid("9c86f320-dee3-4dd1-b972-a303f26b061e"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IRegisteredTask
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    [DispId(3)]
    bool Enabled { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
    void Reserved96();
    void Reserved104();
    void Reserved112();
    void Reserved120();
    void Reserved128();
    void Reserved136();
    void Reserved144();
    [DispId(13)]
    ITaskDefinition Definition { get; }
}

[ComImport, Guid("f5bc8fc5-536d-4f77-b852-fbc1356fdeb6"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITaskDefinition
{
    [DispId(1)]
    IRegistrationInfo RegistrationInfo { get; set; }
    [DispId(2)]
    ITriggerCollection Triggers { get; set; }
    [DispId(7)]
    ITaskSettings Settings { get; set; }
    void Reserved104();
    void Reserved112();
    [DispId(12)]
    IPrincipal Principal { get; set; }
    [DispId(13)]
    IActionCollection Actions { get; set; }
}

[ComImport, Guid("416d8b73-cb41-4ea1-805c-9be9a5ac4a74"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IRegistrationInfo
{
    [DispId(1)]
    string Description { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
}

[ComImport, Guid("85df5081-1b24-4f32-878a-d9d14df4cb77"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITriggerCollection
{
    void Reserved56();
    [DispId(0)]
    ITrigger GetItem(int index);
    void Reserved72();
    [DispId(2)]
    ITrigger Create(int type);
}

[ComImport, Guid("09941815-ea89-4b5b-89e0-2a773801fac3"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITrigger
{
    [DispId(1)]
    int Type { get; }
}

[ComImport, Guid("8fd4711d-2d02-4c8c-87e3-eff699de127e"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITaskSettings
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    void Reserved88();
    void Reserved96();
    [DispId(6)]
    int MultipleInstances { get; set; }
    [DispId(7)]
    bool StopIfGoingOnBatteries { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
    [DispId(8)]
    bool DisallowStartIfOnBatteries { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
    void Reserved152();
    void Reserved160();
    [DispId(10)]
    bool StartWhenAvailable { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
    void Reserved184();
    void Reserved192();
    void Reserved200();
    void Reserved208();
    [DispId(13)]
    string ExecutionTimeLimit { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
    [DispId(14)]
    bool Enabled { [return: MarshalAs(UnmanagedType.VariantBool)] get; [param: MarshalAs(UnmanagedType.VariantBool)] set; }
}

[ComImport, Guid("d98d51e5-c9b4-496a-a9c1-18980261cf0f"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IPrincipal
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    void Reserved80();
    [DispId(3)]
    string UserId { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
    [DispId(4)]
    int LogonType { get; set; }
    void Reserved120();
    void Reserved128();
    [DispId(6)]
    int RunLevel { get; set; }
}

[ComImport, Guid("02820e19-7b98-4ed2-b2e8-fdccceff619b"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IActionCollection
{
    void Reserved56();
    [DispId(0)]
    IAction GetItem(int index);
    void Reserved72();
    void Reserved80();
    void Reserved88();
    [DispId(3)]
    IAction Create(int type);
}

[ComImport, Guid("bae54997-48b1-4cbe-9965-d6be263ebea4"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IAction
{
}

[ComImport, Guid("2faba4c7-4da9-4013-9697-20cc3fd40f85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ITaskService
{
    [DispId(1)]
    ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);
    void Reserved64();
    [DispId(3)]
    ITaskDefinition NewTask(uint flags);
    [DispId(4)]
    void Connect([Optional, MarshalAs(UnmanagedType.Struct)] object? serverName, [Optional, MarshalAs(UnmanagedType.Struct)] object? user, [Optional, MarshalAs(UnmanagedType.Struct)] object? domain, [Optional, MarshalAs(UnmanagedType.Struct)] object? password);
}

[ComImport, Guid("72dade38-fae4-4b3e-baf4-5d009af02b1c"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface ILogonTrigger
{
    [DispId(1)]
    int Type { get; }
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
    [DispId(21)]
    string UserId { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
}

[ComImport, Guid("4c3d624d-fd6b-49a3-b9b7-09cb3cd3f047"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
internal interface IExecAction
{
    void Reserved56();
    void Reserved64();
    void Reserved72();
    [DispId(10)]
    string Path { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
    [DispId(11)]
    string Arguments { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
    [DispId(12)]
    string WorkingDirectory { [return: MarshalAs(UnmanagedType.BStr)] get; [param: MarshalAs(UnmanagedType.BStr)] set; }
}
