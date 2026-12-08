namespace MuseRAM.App;

internal static class ProcessInstanceNames
{
    internal const string SingleInstanceMutexName = @"Local\MuseRAM.9F099702-2E27-47BE-93A8-B538DC2E57F4";
    internal const string ActivationName = @"Local\MuseRAM.Activate.9F099702-2E27-47BE-93A8-B538DC2E57F4";
    internal const string InterfaceMutexName = SingleInstanceMutexName + ".UI";
}
