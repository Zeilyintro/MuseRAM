using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using MuseRAM.Core;

namespace MuseRAM.App;

// HWND properties are independent of WPF and reusable by a future WinUI host.
public static partial class TaskbarIdentity
{
    public const string AppId = "MuseRAM";
    public static string EnginePath => Path.Combine(AppContext.BaseDirectory, "MuseRAM.exe");

    public static void SetProcessIdentity() => Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId));

    public static void SetWindowIdentity(nint window)
    {
        using var apartment = new NativeCom.Apartment();
        var iid = typeof(IWindowPropertyStore).GUID;
        Marshal.ThrowExceptionForHR(SHGetPropertyStoreForWindow(window, in iid, out var pointer));
        var store = NativeCom.Take<IWindowPropertyStore>(pointer);
        try { Apply(store, EnginePath); }
        finally { NativeCom.Release(store); }
    }

    internal static void Apply(IWindowPropertyStore store, string enginePath)
    {
        Set(store, 2, "\"" + enginePath + "\"");
        Set(store, 4, "MuseRAM");
        Set(store, 3, enginePath + ",0");
        Set(store, 5, AppId);
        Marshal.ThrowExceptionForHR(store.Commit());
    }

    private static void Set(IWindowPropertyStore store, uint id, string text)
    {
        var key = new WindowPropertyKey(new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), id);
        var value = new WindowPropertyValue { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(text) }; // VT_LPWSTR
        try { Marshal.ThrowExceptionForHR(store.SetValue(in key, in value)); }
        finally { Marshal.FreeCoTaskMem(value.Pointer); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string id);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetPropertyStoreForWindow(nint window, in Guid iid, out nint store);
}

[StructLayout(LayoutKind.Sequential)]
internal readonly struct WindowPropertyKey(Guid format, uint id)
{
    internal readonly Guid Format = format;
    internal readonly uint Id = id;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct WindowPropertyValue
{
    [FieldOffset(0)] internal ushort Type;
    [FieldOffset(8)] internal nint Pointer;
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
internal partial interface IWindowPropertyStore
{
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetAt(uint index, out WindowPropertyKey key);
    [PreserveSig] int GetValue(in WindowPropertyKey key, out WindowPropertyValue value);
    [PreserveSig] int SetValue(in WindowPropertyKey key, in WindowPropertyValue value);
    [PreserveSig] int Commit();
}
