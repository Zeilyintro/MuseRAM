using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace MuseRAM.Core;

internal static class NativeCom
{
    private static readonly StrategyBasedComWrappers Wrappers = new();

    internal static T Create<T>(Guid classId, Guid interfaceId, int context = 1)
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(in classId, 0, context, in interfaceId, out var pointer));
        return Take<T>(pointer);
    }

    // Takes ownership of the native out pointer even when wrapping/casting fails.
    internal static T Take<T>(nint pointer)
    {
        object? wrapper = null;
        try
        {
            wrapper = Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
            return (T)wrapper;
        }
        catch { Release(wrapper); throw; }
        finally { Marshal.Release(pointer); }
    }

    internal static void Release(object? value)
    {
        if (value is ComObject wrapper) wrapper.FinalRelease();
    }

    internal sealed class Apartment : IDisposable
    {
        private bool _uninitialize;
        internal Apartment()
        {
            // Honor the caller's managed apartment, including a lazily initialized STA.
            // Pool threads use MTA. RPC_E_CHANGED_MODE preserves an existing native apartment.
            var model = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 2u : 0u;
            var hr = CoInitializeEx(0, model);
            if (hr != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(hr);
            _uninitialize = hr >= 0;
        }
        public void Dispose() { if (_uninitialize) { _uninitialize = false; CoUninitialize(); } }
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint model);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid classId, nint outer, int context, in Guid interfaceId, out nint instance);
}

// Wrappers are local to one synchronous call/owning thread. Managed test doubles
// are deliberately ignored; unique source-generated wrappers release exactly once.
internal sealed class NativeComScope : IDisposable
{
    private readonly List<object> _objects = new();
    internal T Own<T>(T value) where T : class { _objects.Add(value); return value; }
    public void Dispose()
    {
        for (var i = _objects.Count - 1; i >= 0; i--) NativeCom.Release(_objects[i]);
        _objects.Clear();
    }
}
