namespace MuseRAM.Engine;

public static class MuseRamProcessIdentity
{
    internal static bool IsInterfaceProcess(int processId, string? executablePath, int engineId, string? enginePath) =>
        processId != engineId && IsOwnProcess(processId, executablePath, engineId, enginePath);

    public static bool IsOwnProcess(int processId, string? executablePath, int engineId, string? enginePath) =>
        processId == engineId || !string.IsNullOrWhiteSpace(enginePath) &&
        !string.IsNullOrWhiteSpace(executablePath) &&
        (string.Equals(executablePath, enginePath, StringComparison.OrdinalIgnoreCase) ||
         IsSiblingInterface(executablePath.AsSpan(), enginePath.AsSpan()));

    private static bool IsSiblingInterface(ReadOnlySpan<char> path, ReadOnlySpan<char> engine)
    {
        var name = Path.GetFileName(path);
        return (name.Equals("MuseRAM.UI.exe", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("MuseRAM.UI.exe.old", StringComparison.OrdinalIgnoreCase)) &&
            Path.GetDirectoryName(path).Equals(Path.GetDirectoryName(engine), StringComparison.OrdinalIgnoreCase);
    }
}
