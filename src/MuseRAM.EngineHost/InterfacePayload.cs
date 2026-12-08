using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MuseRAM.App;

internal sealed record PayloadFile(string Path, long Length, string Sha256);
internal sealed record PayloadManifest(int Format, PayloadFile[] Files);

[JsonSerializable(typeof(PayloadManifest))]
internal partial class PayloadJson : JsonSerializerContext;

internal static class InterfacePayload
{
    internal static void CleanupOldFiles()
    {
        using var stream = typeof(InterfacePayload).Assembly.GetManifestResourceStream("MuseRAM.Interface.json");
        if (stream is null) return;
        var manifest = JsonSerializer.Deserialize(stream, PayloadJson.Default.PayloadManifest)
            ?? throw new InvalidDataException("Missing interface manifest.");
        if (manifest.Format != 1 || manifest.Files is not { Length: > 0 })
            throw new InvalidDataException("Invalid interface manifest.");
        var operations = new PayloadOperations();
        foreach (var file in manifest.Files)
            operations.CleanupOld(ValidatePath(AppContext.BaseDirectory, file.Path) + ".old");
    }

    internal static string EnsureAvailable(string? directory = null)
    {
        directory ??= AppContext.BaseDirectory;
        var assembly = typeof(InterfacePayload).Assembly;
        using var manifest = assembly.GetManifestResourceStream("MuseRAM.Interface.json");
        using var archive = assembly.GetManifestResourceStream("MuseRAM.Interface.zip");
        return EnsureAvailable(directory, manifest, archive, new PayloadOperations());
    }

    internal static string EnsureAvailable(string directory, Stream? manifestStream, Stream? archiveStream,
        PayloadOperations operations)
    {
        var interfacePath = Path.Combine(directory, "MuseRAM.UI.exe");
        // A normal build has no embedded payload. It may use the UI copied by the developer.
        if (manifestStream is null && archiveStream is null)
            return File.Exists(interfacePath) ? interfacePath
                : throw new FileNotFoundException("MuseRAM.UI.exe is missing; build or publish the interface first.", interfacePath);
        if (manifestStream is null || archiveStream is null) throw new InvalidDataException("Incomplete interface payload.");
        var manifest = JsonSerializer.Deserialize(manifestStream, PayloadJson.Default.PayloadManifest)
            ?? throw new InvalidDataException("Missing interface manifest.");
        if (manifest.Format != 1 || manifest.Files is not { Length: > 0 })
            throw new InvalidDataException("Invalid interface manifest.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Validate the entire manifest before touching the destination.
        foreach (var file in manifest.Files)
        {
            ValidatePath(directory, file.Path);
            if (file.Length < 0 || file.Sha256 is null || file.Sha256.Length != 64 ||
                !file.Sha256.All(Uri.IsHexDigit) || !seen.Add(file.Path))
                throw new InvalidDataException("Invalid interface file metadata.");
        }
        if (!seen.Contains("MuseRAM.UI.exe")) throw new InvalidDataException("Interface entry is missing.");
        using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var file in manifest.Files)
        {
            var target = ValidatePath(directory, file.Path);
            operations.CleanupOld(target + ".old");
            if (Matches(target, file)) continue;
            var entry = archive.GetEntry(file.Path)
                ?? throw new InvalidDataException("Missing archive entry: " + file.Path);
            if (entry.Length != file.Length) throw new InvalidDataException("Archive length mismatch: " + file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var input = entry.Open())
                using (var output = operations.Create(temporary)) input.CopyTo(output);
                if (!Matches(temporary, file)) throw new InvalidDataException("Archive hash mismatch: " + file.Path);
                try { operations.Install(temporary, target); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && File.Exists(target))
                {
                    // Windows permits renaming an executing image, but not overwriting it.
                    operations.RenameOld(target, target + ".old");
                    try { operations.Install(temporary, target); }
                    catch
                    {
                        operations.Install(target + ".old", target);
                        throw;
                    }
                }
            }
            finally { operations.CleanupOld(temporary); }
        }
        return interfacePath;
    }

    private static string ValidatePath(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Contains('\\') || relative.Contains(':') ||
            relative.Split('/').Any(part => part is "" or "." or "..") ||
            relative.EndsWith(".old", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(relative))
            throw new InvalidDataException("Invalid relative payload path.");
        var baseDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var root = baseDirectory + Path.DirectorySeparatorChar;
        var target = Path.GetFullPath(Path.Combine(directory, relative));
        if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Payload escaped its directory.");
        // Do not traverse junctions/symlinks in an existing installation.
        for (var current = Path.GetDirectoryName(target); current is not null; current = Path.GetDirectoryName(current))
        {
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Payload directory contains a reparse point.");
            if (string.Equals(current, baseDirectory, StringComparison.OrdinalIgnoreCase)) break;
        }
        if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Payload file is a reparse point.");
        return target;
    }

    private static bool Matches(string path, PayloadFile file)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != file.Length) return false;
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}

internal class PayloadOperations
{
    internal virtual Stream Create(string path) => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    internal virtual void Install(string source, string target) => File.Move(source, target, overwrite: true);
    internal virtual void RenameOld(string target, string old) => File.Move(target, old);
    internal virtual void CleanupOld(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
