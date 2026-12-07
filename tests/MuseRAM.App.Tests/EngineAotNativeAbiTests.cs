using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MuseRAM.Core;

namespace MuseRAM.App.Tests;

// In-memory native COM objects only. No Windows scheduler or user data is touched.
public sealed unsafe class EngineAotNativeAbiTests
{
    private static readonly List<string> Calls = [];
    private static readonly List<TaskVariant> Arguments = [];
    private static nint _folder;

    [Fact]
    public void GeneratedServiceAndFolderUseDualSlotsAndNativeVariants()
    {
        Calls.Clear(); Arguments.Clear();
        using var serviceNative = new NativeObject(11);
        using var folderNative = new NativeObject(18);
        using var definitionNative = new NativeObject(21);
        _folder = folderNative.Pointer;
        serviceNative.Table[7] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)&GetFolder;
        serviceNative.Table[10] = (nint)(delegate* unmanaged[Stdcall]<nint, TaskVariant, TaskVariant, TaskVariant, TaskVariant, int>)&Connect;
        folderNative.Table[17] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, int, TaskVariant, TaskVariant, int, TaskVariant, nint*, int>)&Register;
        using var scope = new NativeComScope();
        var service = scope.Own(NativeCom.Take<ITaskService>(serviceNative.AddRef()));
        service.Connect();
        Assert.Equal(4, Arguments.Count);
        Assert.All(Arguments, value => { Assert.Equal(10, value.Type); Assert.Equal(unchecked((int)0x80020004), (int)value.Value); });
        Arguments.Clear();
        service.Connect(null, null, null, null);
        Assert.All(Arguments, value => Assert.Equal(0, value.Type));
        var folder = scope.Own(service.GetFolder("\\中文"));
        var definition = scope.Own(NativeCom.Take<ITaskDefinition>(definitionNative.AddRef()));
        // A failed HRESULT also exercises BSTR/custom-marshaller cleanup in generated finally blocks.
        var error = Assert.Throws<COMException>(() => folder.RegisterTaskDefinition("MuseRAM", definition,
            6, "S-1-5-21-123", null, 3, null));
        Assert.Equal(unchecked((int)0x80004005), error.HResult);
        Assert.Equal(new[] { "connect", "connect", "folder:\\中文", "register:MuseRAM:6:S-1-5-21-123:3" }, Calls);
        scope.Dispose();
        Assert.Equal(1, serviceNative.References);
        Assert.Equal(1, folderNative.References);
        Assert.Equal(1, definitionNative.References);
    }

    [Fact]
    public void AllDualInterfaceSlotsMatchOriginalTypeLibraryDeclarations()
    {
        var assembly = typeof(EngineAotNativeAbiTests).Assembly;
        foreach (var old in assembly.GetTypes().Where(t => t.Namespace == "MuseRAM.App.Tests.AotBaseline" &&
                     t.IsInterface && t.GetCustomAttributes(typeof(InterfaceTypeAttribute), false)
                         .Cast<InterfaceTypeAttribute>().Any(a => a.Value == ComInterfaceType.InterfaceIsDual)))
        {
            var current = typeof(LocalSettings).Assembly.GetTypes().Single(t => t.IsInterface && t.GUID == old.GUID);
            Assert.Equal(typeof(ITaskDispatchSlots), Assert.Single(current.GetInterfaces()));
            Assert.Equal(4, typeof(ITaskDispatchSlots).GetMethods().Length);
            var expected = old.GetMethods().OrderBy(m => m.MetadataToken).Select(m =>
                m.Name.StartsWith("get_") ? "Get" + m.Name[4..] :
                m.Name.StartsWith("set_") ? "Set" + m.Name[4..] : m.Name);
            Assert.Equal(expected, current.GetMethods().Where(m => !typeof(ITaskDispatchSlots).GetMethods().Any(b => b.Name == m.Name))
                .OrderBy(m => m.MetadataToken).Select(m => m.Name));
        }
    }

    [Fact]
    public void GeneratedVariantBoolAndBstrRoundTripAndRelease()
    {
        using var native = new NativeObject(12);
        native.Table[10] = (nint)(delegate* unmanaged[Stdcall]<nint, short*, int>)&GetEnabled;
        native.Table[11] = (nint)(delegate* unmanaged[Stdcall]<nint, short, int>)&SetEnabled;
        using (var scope = new NativeComScope())
        {
            var task = scope.Own(NativeCom.Take<IRegisteredTask>(native.AddRef()));
            Assert.True(task.GetEnabled());
            task.SetEnabled(true);
            Assert.False(task.GetEnabled());
            task.SetEnabled(false);
            Assert.True(task.GetEnabled());
        }
        Assert.Equal(1, native.References);
        native.Table[10] = (nint)(delegate* unmanaged[Stdcall]<nint, nint*, int>)&GetPath;
        native.Table[11] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, int>)&SetPath;
        using (var scope = new NativeComScope())
        {
            var action = scope.Own(NativeCom.Take<IExecAction>(native.AddRef()));
            Assert.Equal("中文 <&>", action.GetPath());
            action.SetPath("中文 <&>");
        }
        Assert.Equal(1, native.References);
    }

    private static short _enabled = -1;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetEnabled(nint self, short* enabled) { *enabled = _enabled; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetEnabled(nint self, short enabled)
    { _enabled = enabled == -1 ? (short)0 : (short)-1; return enabled is -1 or 0 ? 0 : unchecked((int)0x80070057); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetPath(nint self, nint* path) { *path = Marshal.StringToBSTR("中文 <&>"); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetPath(nint self, nint path) => Marshal.PtrToStringBSTR(path) == "中文 <&>" ? 0 : unchecked((int)0x80070057);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Connect(nint self, TaskVariant server, TaskVariant user, TaskVariant domain, TaskVariant password)
    { Calls.Add("connect"); Arguments.AddRange([server, user, domain, password]); return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int GetFolder(nint self, nint path, nint* result)
    {
        Calls.Add("folder:" + Marshal.PtrToStringBSTR(path));
        ++((int*)_folder)[IntPtr.Size / sizeof(int)];
        *result = _folder;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Register(nint self, nint path, nint definition, int flags, TaskVariant user,
        TaskVariant password, int logon, TaskVariant sddl, nint* result)
    {
        *result = 0;
        Calls.Add($"register:{Marshal.PtrToStringBSTR(path)}:{flags}:{Marshal.PtrToStringBSTR(user.Value)}:{logon}");
        // Do not assert/throw across the unmanaged boundary.
        return user.Type == 8 && password.Type == 0 && sddl.Type == 0 && definition != 0
            ? unchecked((int)0x80004005) : unchecked((int)0x80070057);
    }

    private sealed class NativeObject : IDisposable
    {
        internal readonly nint* Table;
        internal readonly nint Pointer;
        internal int References => ((int*)Pointer)[IntPtr.Size / sizeof(int)];
        internal NativeObject(int slots)
        {
            Table = (nint*)NativeMemory.AllocZeroed((nuint)slots, (nuint)IntPtr.Size);
            Pointer = (nint)NativeMemory.AllocZeroed(2, (nuint)IntPtr.Size);
            *(nint*)Pointer = (nint)Table;
            ((int*)Pointer)[IntPtr.Size / sizeof(int)] = 1;
            Table[0] = (nint)(delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&Query;
            Table[1] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Retain;
            Table[2] = (nint)(delegate* unmanaged[Stdcall]<nint, uint>)&Release;
        }
        internal nint AddRef() { ++((int*)Pointer)[IntPtr.Size / sizeof(int)]; return Pointer; }
        public void Dispose() { NativeMemory.Free((void*)Pointer); NativeMemory.Free(Table); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Query(nint self, Guid* iid, nint* result)
    {
        ++((int*)self)[IntPtr.Size / sizeof(int)];
        *result = self;
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Retain(nint self) => (uint)++((int*)self)[IntPtr.Size / sizeof(int)];
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint Release(nint self) => (uint)--((int*)self)[IntPtr.Size / sizeof(int)];
}
