namespace MuseRAM.Engine;

public static class MuseRamProcessIdentity
{
    internal static bool IsInterfaceProcess(int processId, string? executablePath, int engineId, string? enginePath) =>
        processId != engineId && IsOwnProcess(processId, executablePath, engineId, enginePath);

    public static bool IsOwnProcess(int processId, string? executablePath, int engineId, string? enginePath) =>
        processId == engineId || !string.IsNullOrWhiteSpace(enginePath) &&
        !string.IsNullOrWhiteSpace(executablePath) &&
        string.Equals(executablePath, enginePath, StringComparison.OrdinalIgnoreCase);
}
