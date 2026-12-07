using System.Runtime.InteropServices;
using MuseRAM.Engine;
using static MuseRAM.Engine.AudioSessionProbe;

namespace MuseRAM.App.Tests;

public sealed class EngineAotAudioTests
{
    [Fact]
    public void EndpointsSessionsAndActivationParametersMatchOriginalSequence()
    {
        var fake = new Audio();
        var values = ActiveProcessIds(() => fake, pointer => { Assert.Equal(123, pointer); return fake; });
        Assert.NotNull(values);
        Assert.Equal(new[] { 100 }, values.Order().ToArray());
        Assert.Equal(new[] { "enum:2:1", "devices", "device:0", "activate", "sessions", "count",
            "session:0", "session:1", "session:2", "session:3", "session:4", "session:5" }, fake.Calls);
        fake.Failure = true;
        Assert.Null(ActiveProcessIds(() => fake, _ => fake));
        Assert.Null(ActiveProcessIds(() => throw new COMException(), _ => fake));
    }

    private sealed class Audio : IMMDeviceEnumerator, IMMDeviceCollection, IMMDevice, IAudioSessionManager2, IAudioSessionEnumerator, IAudioSessionControl2
    {
        internal List<string> Calls = [];
        internal bool Failure;
        private int _session;
        int IMMDeviceEnumerator.EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices) { devices = this; Calls.Add($"enum:{dataFlow}:{stateMask}"); return Failure ? -1 : 0; }
        int IMMDeviceCollection.GetCount(out uint count) { count = 1; Calls.Add("devices"); return 0; }
        int IMMDeviceCollection.Item(uint index, out IMMDevice device) { device = this; Calls.Add($"device:{index}"); return 0; }
        int IMMDevice.Activate(ref Guid interfaceId, int classContext, IntPtr activationParams, out nint instance) { Assert.Equal(typeof(IAudioSessionManager2).GUID, interfaceId); Assert.Equal(0x17, classContext); Assert.Equal(0, activationParams); Calls.Add("activate"); instance = 123; return 0; }
        int IAudioSessionManager2.GetAudioSessionControl(IntPtr sessionGuid, int streamFlags, out IntPtr sessionControl) { throw new NotSupportedException(); }
        int IAudioSessionManager2.GetSimpleAudioVolume(IntPtr sessionGuid, int streamFlags, out IntPtr audioVolume) { throw new NotSupportedException(); }
        int IAudioSessionManager2.GetSessionEnumerator(out IAudioSessionEnumerator sessions) { sessions = this; Calls.Add("sessions"); return 0; }
        int IAudioSessionEnumerator.GetCount(out int count) { count = 6; Calls.Add("count"); return 0; }
        int IAudioSessionEnumerator.GetSession(int index, out IAudioSessionControl2 session) { _session = index; session = this; Calls.Add($"session:{index}"); return index == 5 ? -1 : 0; }
        int IAudioSessionControl2.GetState(out int state) { state = _session == 1 ? 0 : 1; return _session == 4 ? -1 : 0; }
        int IAudioSessionControl2.GetDisplayName(out IntPtr name) { throw new NotSupportedException(); }
        int IAudioSessionControl2.SetDisplayName(IntPtr name, IntPtr eventContext) { throw new NotSupportedException(); }
        int IAudioSessionControl2.GetIconPath(out IntPtr path) { throw new NotSupportedException(); }
        int IAudioSessionControl2.SetIconPath(IntPtr path, IntPtr eventContext) { throw new NotSupportedException(); }
        int IAudioSessionControl2.GetGroupingParam(out Guid groupingId) { throw new NotSupportedException(); }
        int IAudioSessionControl2.SetGroupingParam(IntPtr groupingId, IntPtr eventContext) { throw new NotSupportedException(); }
        int IAudioSessionControl2.RegisterAudioSessionNotification(IntPtr client) { throw new NotSupportedException(); }
        int IAudioSessionControl2.UnregisterAudioSessionNotification(IntPtr client) { throw new NotSupportedException(); }
        int IAudioSessionControl2.GetSessionIdentifier(out IntPtr identifier) { throw new NotSupportedException(); }
        int IAudioSessionControl2.GetSessionInstanceIdentifier(out IntPtr identifier) { throw new NotSupportedException(); }
        int IAudioSessionControl2.GetProcessId(out uint processId) { processId = _session switch { 2 => 0, 3 => uint.MaxValue, _ => 100 }; return 0; }
    }
}
