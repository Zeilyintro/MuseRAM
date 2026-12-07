using System.Runtime.InteropServices;

namespace MuseRAM.App.Tests.AotBaseline;

/// <summary>
/// Processes with an active audio session on any active playback or recording device (WASAPI
/// session manager). Used to refuse freezing a program that is playing sound or holding the
/// microphone (a voice call, music, an audio router such as Sonar).
/// </summary>
internal static class AudioSessionProbe
{
    private const int DeviceStateActive = 0x1;
    private const int ClsCtxAll = 0x17;
    private const int AudioSessionStateActive = 1;

    /// <summary>Null when the audio system could not be queried.</summary>
    public static IReadOnlySet<int>? ActiveProcessIds()
    {
        var result = new HashSet<int>();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            // eAll = 2: playback and recording endpoints.
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(2, DeviceStateActive, out var devices));
            Marshal.ThrowExceptionForHR(devices.GetCount(out var count));
            for (uint index = 0; index < count; index++)
            {
                if (devices.Item(index, out var device) != 0) continue;
                try
                {
                    var managerId = typeof(IAudioSessionManager2).GUID;
                    if (device.Activate(ref managerId, ClsCtxAll, IntPtr.Zero, out var managerObject) != 0) continue;
                    var manager = (IAudioSessionManager2)managerObject;
                    if (manager.GetSessionEnumerator(out var sessions) != 0) continue;
                    if (sessions.GetCount(out var sessionCount) != 0) continue;
                    for (var sessionIndex = 0; sessionIndex < sessionCount; sessionIndex++)
                    {
                        if (sessions.GetSession(sessionIndex, out var control) != 0) continue;
                        try
                        {
                            if (control.GetState(out var state) == 0 && state == AudioSessionStateActive &&
                                control.GetProcessId(out var processId) == 0 && processId is > 0 and <= int.MaxValue)
                                result.Add((int)processId);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(control);
                        }
                    }
                    Marshal.ReleaseComObject(sessions);
                    Marshal.ReleaseComObject(manager);
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
            Marshal.ReleaseComObject(devices);
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid interfaceId, int classContext, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int streamFlags, out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int streamFlags, out IntPtr audioVolume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingId);
        [PreserveSig] int SetGroupingParam(IntPtr groupingId, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr identifier);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr identifier);
        [PreserveSig] int GetProcessId(out uint processId);
    }
}
