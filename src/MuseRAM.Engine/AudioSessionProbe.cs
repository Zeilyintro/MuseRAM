using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using MuseRAM.Core;

namespace MuseRAM.Engine;

/// <summary>
/// Processes with an active audio session on any active playback or recording device (WASAPI
/// session manager). Used to refuse freezing a program that is playing sound or holding the
/// microphone (a voice call, music, an audio router such as Sonar).
/// </summary>
internal static partial class AudioSessionProbe
{
    private const int DeviceStateActive = 0x1;
    private const int ClsCtxAll = 0x17;
    private const int AudioSessionStateActive = 1;

    /// <summary>Null when the audio system could not be queried.</summary>
    public static IReadOnlySet<int>? ActiveProcessIds()
    {
        try
        {
            return ActiveProcessIds(() => NativeCom.Create<IMMDeviceEnumerator>(
                new("BCDE0395-E52F-467C-8E3D-C4579291692E"), typeof(IMMDeviceEnumerator).GUID),
                NativeCom.Take<IAudioSessionManager2>);
        }
        catch { return null; }
    }

    internal static IReadOnlySet<int>? ActiveProcessIds(Func<IMMDeviceEnumerator> createEnumerator,
        Func<nint, IAudioSessionManager2> wrapManager)
    {
        var result = new HashSet<int>();
        using var apartment = new NativeCom.Apartment();
        using var scope = new NativeComScope();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = createEnumerator();
            // eAll = 2: playback and recording endpoints.
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(2, DeviceStateActive, out var devices));
            scope.Own(devices);
            Marshal.ThrowExceptionForHR(devices.GetCount(out var count));
            for (uint index = 0; index < count; index++)
            {
                if (devices.Item(index, out var device) != 0) continue;
                using var endpoint = new NativeComScope();
                try
                {
                    var managerId = typeof(IAudioSessionManager2).GUID;
                    if (device.Activate(ref managerId, ClsCtxAll, IntPtr.Zero, out var managerObject) != 0) continue;
                    var manager = endpoint.Own(wrapManager(managerObject));
                    if (manager.GetSessionEnumerator(out var sessions) != 0) continue;
                    endpoint.Own(sessions);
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
                            NativeCom.Release(control);
                        }
                    }
                }
                finally
                {
                    endpoint.Dispose();
                    NativeCom.Release(device);
                }
            }
            return result;
        }
        catch
        {
            return null;
        }
        finally
        {
            scope.Dispose();
            if (enumerator is not null) NativeCom.Release(enumerator);
        }
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    internal partial interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IMMDeviceCollection>))] out IMMDeviceCollection devices);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    internal partial interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IMMDevice>))] out IMMDevice device);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    internal partial interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid interfaceId, int classContext, IntPtr activationParams,
            out nint instance);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    internal partial interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int streamFlags, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IntPtr>))] out IntPtr sessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int streamFlags, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IntPtr>))] out IntPtr audioVolume);
        // IAudioSessionManager2
        [PreserveSig] int GetSessionEnumerator([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAudioSessionEnumerator>))] out IAudioSessionEnumerator sessions);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    internal partial interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAudioSessionControl2>))] out IAudioSessionControl2 session);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    internal partial interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IntPtr>))] out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
        [PreserveSig] int GetIconPath([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IntPtr>))] out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingId);
        [PreserveSig] int SetGroupingParam(IntPtr groupingId, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IntPtr>))] out IntPtr identifier);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IntPtr>))] out IntPtr identifier);
        [PreserveSig] int GetProcessId(out uint processId);
    }
}
