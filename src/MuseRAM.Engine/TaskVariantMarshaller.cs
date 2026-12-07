using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace MuseRAM.Engine;

[StructLayout(LayoutKind.Sequential)]
internal struct TaskVariant
{
    internal ushort Type;
    private ushort _reserved1, _reserved2, _reserved3;
    internal nint Value;
    private nint _recordInfo;
}

// Only the three values used by the task scheduler API: null=VT_EMPTY,
// omitted optional argument=VT_ERROR/DISP_E_PARAMNOTFOUND, string=VT_BSTR.
[CustomMarshaller(typeof(object), MarshalMode.ManagedToUnmanagedIn, typeof(TaskVariantMarshaller))]
internal static class TaskVariantMarshaller
{
    public static TaskVariant ConvertToUnmanaged(object? value) => value switch
    {
        null => default,
        Missing => new TaskVariant { Type = 10, Value = unchecked((int)0x80020004) },
        string text => new TaskVariant { Type = 8, Value = Marshal.StringToBSTR(text) },
        _ => throw new ArgumentException("Unsupported task scheduler VARIANT.", nameof(value))
    };

    public static void Free(TaskVariant value)
    {
        if (value.Type == 8) Marshal.FreeBSTR(value.Value);
    }
}
