using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace MuseRAM.Core;

internal sealed partial class VirtualDesktopWindowQuery : IDisposable
{
    private static readonly Guid ManagerClassId = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");
    private readonly object _comObject;
    private readonly NativeCom.Apartment? _apartment;
    private readonly IVirtualDesktopManager _manager;

    internal VirtualDesktopWindowQuery(object comObject, IVirtualDesktopManager manager, NativeCom.Apartment? apartment = null)
    {
        _comObject = comObject;
        _apartment = apartment;
        _manager = manager;
    }

    internal static VirtualDesktopWindowQuery? TryCreate()
    {
        if (!OperatingSystem.IsWindows()) return null;
        NativeCom.Apartment? apartment = null;
        try
        {
            apartment = new NativeCom.Apartment();
            var manager = NativeCom.Create<IVirtualDesktopManager>(ManagerClassId, typeof(IVirtualDesktopManager).GUID);
            return new VirtualDesktopWindowQuery(manager, manager, apartment);
        }
        catch
        {
            apartment?.Dispose();
            return null;
        }
    }

    internal bool IsOnCurrentDesktopOrUnknown(IntPtr window)
    {
        try
        {
            var result = _manager.IsWindowOnCurrentVirtualDesktop(window, out var isOnCurrentDesktop);
            return result != 0 || isOnCurrentDesktop;
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            NativeCom.Release(_comObject);
        }
        catch
        {
            // A failed cleanup must not invalidate an otherwise reliable process sample.
        }
        finally { _apartment?.Dispose(); }
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
    [Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B")]
    internal partial interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(
            IntPtr topLevelWindow,
            [MarshalAs(UnmanagedType.Bool)] out bool isOnCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(IntPtr topLevelWindow, in Guid desktopId);
    }
}
