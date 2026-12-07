using System.IO;
using System.Text.Json;

namespace MuseRAM.Engine.ConfigSync;

public static class SyncStateStore
{
    public static SyncState Load(string directory)
    {
        try
        {
            var state = StreamingJson.Read<SyncState>(Path.Combine(directory, "sync-state.json"), SyncJsonContext.Default.SyncState);
            if (state is null || !Guid.TryParse(state.DeviceId, out _) || state.Items is null ||
                state.Items.Any(pair => pair.Value is null || string.IsNullOrWhiteSpace(pair.Value.ContentHash) || string.IsNullOrWhiteSpace(pair.Value.DeviceId)))
                return new SyncState();
            return state;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return new SyncState();
        }
    }

    /// <summary>Returns false on a persistence failure; the previous file is preserved.</summary>
    public static bool Save(string directory, SyncState state)
    {
        try
        {
            AtomicSyncFile.Write(Path.Combine(directory, "sync-state.json"), file => StreamingJson.Write(file, state, SyncJsonContext.Default.SyncState));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}

internal static class AtomicSyncFile
{
    internal static void Write(string path, string contents, bool overwrite = true)
    {
        Write(path, file =>
        {
            using var writer = new StreamWriter(file, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(contents);
        }, overwrite);
    }

    internal static void Write(string path, Action<FileStream> write, bool overwrite = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // Preserve the BOM emitted by the original StreamWriter(Encoding.UTF8).
                file.Write(System.Text.Encoding.UTF8.Preamble);
                write(file);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
