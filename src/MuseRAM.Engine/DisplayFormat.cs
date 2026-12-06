namespace MuseRAM.Engine;

public static class DisplayFormat
{
    public static string Bytes(long bytes)
    {
        var value = Math.Max(0, bytes);
        return value >= 1024L * 1024 * 1024
            ? $"{value / (1024d * 1024 * 1024):0.0} GB"
            : $"{value / (1024d * 1024):0} MB";
    }

    public static string Bytes(ulong bytes) => bytes >= 1024UL * 1024 * 1024
        ? $"{bytes / (1024d * 1024 * 1024):0.0} GB"
        : $"{bytes / (1024d * 1024):0} MB";

    public static string SignedBytes(long bytes) => bytes >= 0 ? $"+{Bytes(bytes)}" : $"-{Bytes(Math.Abs(bytes))}";
}
