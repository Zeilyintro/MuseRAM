using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace MuseRAM.Engine;

public enum UpdateCheckFrequency
{
    EveryStartup,
    Daily,
    Weekly,
    ManualOnly
}

public static class UpdateConfiguration
{
    public const string RepositoryUrl = "https://github.com/Zeilyintro/MuseRAM";
    public const string FeedUrl = "https://github.com/Zeilyintro/MuseRAM/releases/latest/download/update.json";
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan FeedResponseTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AutomaticRetryDelay = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Two choices: automatic or manual. Automatic means the engine checks once shortly after it starts
/// (tray included) and then at most once a day while it keeps running; the window offers the update
/// when it opens. Daily and Weekly are kept only so older settings files still load: they count as
/// automatic.
/// </summary>
public static class UpdateCheckPolicy
{
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromDays(1);
    public static readonly TimeSpan FailedRetryDelay = TimeSpan.FromHours(1);

    public static bool IsAutomatic(UpdateCheckFrequency frequency) => frequency != UpdateCheckFrequency.ManualOnly;

    public static UpdateCheckFrequency Normalize(UpdateCheckFrequency frequency) =>
        IsAutomatic(frequency) ? UpdateCheckFrequency.EveryStartup : UpdateCheckFrequency.ManualOnly;

    /// <param name="lastAttempt">Last automatic check of this engine run; null before the first.</param>
    public static bool IsDue(UpdateCheckFrequency frequency, DateTimeOffset? lastAttempt, bool lastFailed, DateTimeOffset now) =>
        IsAutomatic(frequency) &&
        (!lastAttempt.HasValue || now - lastAttempt.Value >= (lastFailed ? FailedRetryDelay : RecheckInterval));

    /// <summary>
    /// Whether the window should pop the update dialog by itself. "Not this version" lasts until a
    /// newer version; "later" lasts until the engine restarts.
    /// </summary>
    public static bool ShouldPrompt(Version available, string? suppressedVersion, string? deferredVersion,
        DateTimeOffset? deferredAt, DateTimeOffset engineStartedAt)
    {
        var version = available.ToString();
        if (string.Equals(suppressedVersion, version, StringComparison.OrdinalIgnoreCase)) return false;
        return !(string.Equals(deferredVersion, version, StringComparison.OrdinalIgnoreCase) &&
                 deferredAt is { } at && at >= engineStartedAt);
    }
}

public sealed record UpdateAsset(Version Version, Uri DownloadUri, string Sha256, string FileName)
{
    public string ReleaseNotes { get; init; } = string.Empty;
}
public sealed record UpdateCheckResult(bool IsAvailable, UpdateAsset? Asset, string Message);

public sealed class UpdateFeedClient
{
    private readonly HttpClient _httpClient;

    public UpdateFeedClient(HttpClient httpClient) => _httpClient = httpClient;

    public async Task<UpdateCheckResult> CheckAsync(Uri feedUri, Version currentVersion, CancellationToken cancellationToken = default)
    {
        if (!UpdateUriPolicy.IsHttps(feedUri))
            throw new ArgumentException("更新清单必须使用 HTTPS。", nameof(feedUri));

        using var response = await _httpClient.GetAsync(feedUri, cancellationToken).ConfigureAwait(false);
        UpdateUriPolicy.EnsureHttpsResponse(response, "更新清单");
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var manifest = await JsonSerializer.DeserializeAsync<UpdateManifest>(stream, UpdateJsonContext.Default.UpdateManifest, cancellationToken).ConfigureAwait(false);
        if (manifest is null ||
            !Version.TryParse(manifest.Version, out var latestVersion) ||
            !Uri.TryCreate(manifest.DownloadUrl, UriKind.Absolute, out var downloadUri) ||
            !UpdateUriPolicy.IsHttps(downloadUri) ||
            !IsSha256(manifest.Sha256))
        {
            return new UpdateCheckResult(false, null, "更新清单无效。");
        }

        var fileName = Path.GetFileName(downloadUri.LocalPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "MuseRAM.exe";
        var asset = new UpdateAsset(latestVersion, downloadUri, manifest.Sha256!.ToUpperInvariant(), fileName)
        {
            ReleaseNotes = manifest.ReleaseNotes?.Trim() ?? string.Empty
        };
        return latestVersion > currentVersion
            ? new UpdateCheckResult(true, asset, $"发现 MuseRAM {latestVersion}。")
            : new UpdateCheckResult(false, asset, "当前已是最新版本。");
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    internal sealed class UpdateManifest
    {
        public string? Version { get; set; }
        public string? DownloadUrl { get; set; }
        public string? Sha256 { get; set; }
        public string? ReleaseNotes { get; set; }
    }
}

/// <summary>Total is null when the server does not send a length.</summary>
public sealed record UpdateDownloadProgress(long ReceivedBytes, long? TotalBytes);

public sealed class UpdatePackageDownloader
{
    public static readonly TimeSpan DefaultResponseTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(60);
    private readonly HttpClient _httpClient;

    public UpdatePackageDownloader(HttpClient httpClient) => _httpClient = httpClient;

    public async Task<string> DownloadAsync(
        UpdateAsset asset,
        string updateDirectory,
        CancellationToken cancellationToken = default,
        TimeSpan? responseTimeout = null,
        TimeSpan? idleTimeout = null,
        IProgress<UpdateDownloadProgress>? progress = null)
    {
        if (!UpdateUriPolicy.IsHttps(asset.DownloadUri))
            throw new ArgumentException("更新包必须使用 HTTPS。", nameof(asset));

        UpdateStorage.EnsureAllowed(updateDirectory);
        Directory.CreateDirectory(updateDirectory);
        var destination = Path.Combine(updateDirectory, $"MuseRAM-{asset.Version}.exe");
        var temporary = destination + ".download";
        try
        {
            using var responseCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            responseCancellation.CancelAfter(responseTimeout ?? DefaultResponseTimeout);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.GetAsync(
                    asset.DownloadUri,
                    HttpCompletionOption.ResponseHeadersRead,
                    responseCancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("连接更新服务器超时。");
            }
            using (response)
            {
            UpdateUriPolicy.EnsureHttpsResponse(response, "更新包");
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            long received = 0;
            var total = response.Content.Headers.ContentLength;
            progress?.Report(new(0, total));
            var inactivityLimit = idleTimeout ?? DefaultIdleTimeout;
            while (true)
            {
                using var idleCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idleCancellation.CancelAfter(inactivityLimit);
                try
                {
                    read = await source.ReadAsync(buffer, idleCancellation.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException($"更新下载连续 {inactivityLimit.TotalSeconds:0} 秒未收到数据。");
                }
                if (read <= 0) break;
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                received += read;
                progress?.Report(new(received, total));
            }
            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            var actualHash = hash.GetHashAndReset();
            var expectedHash = Convert.FromHexString(asset.Sha256);
            if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                throw new InvalidDataException("下载文件的 SHA256 与更新清单不一致。");
            await target.DisposeAsync().ConfigureAwait(false);
            File.Move(temporary, destination, true);
            return destination;
            }
        }
        catch
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            throw;
        }
    }
}

public static class UpdateUriPolicy
{
    public static bool IsHttps(Uri uri) =>
        uri.IsAbsoluteUri &&
        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(uri.Host);

    public static void EnsureHttpsResponse(HttpResponseMessage response, string resourceName)
    {
        ArgumentNullException.ThrowIfNull(response);
        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is null || !IsHttps(finalUri))
        {
            throw new InvalidDataException($"{resourceName}重定向到了非 HTTPS 地址。");
        }
    }
}

public static class UpdateStorage
{
    public static string ValidateStagedExecutable(string? path, string directory)
    {
        EnsureAllowed(directory);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("Invalid staged update path.");
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(Path.GetFullPath(directory), fullPath);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !Path.GetExtension(fullPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid staged update path.");
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Staged update not found.", fullPath);
        // Do not allow a junction or symbolic link to escape the configured update directory.
        for (FileSystemInfo? entry = new FileInfo(fullPath); entry is not null;
            entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Linked update paths are not supported.");
        return fullPath;
    }

    public static string Resolve(string? configuredDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredDirectory));
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (current.Name.Equals("MuseRAM-DevTools", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(current.FullName, "MuseRAM-Updates");
            current = current.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "MuseRAM-Updates");
    }

    public static void EnsureAllowed(string directory)
    {
        var fullPath = Path.GetFullPath(directory);
        var systemRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (!string.IsNullOrWhiteSpace(systemRoot) &&
            string.Equals(Path.GetPathRoot(fullPath), systemRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("更新缓存目录不能位于系统盘，请指定其他磁盘。");
    }

    public static int CleanupExpired(string directory, DateTimeOffset now, TimeSpan lifetime)
    {
        if (!Directory.Exists(directory)) return 0;
        EnsureAllowed(directory);
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "MuseRAM-*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".download", StringComparison.OrdinalIgnoreCase) ||
                  name.EndsWith(".new", StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                if (now - File.GetLastWriteTimeUtc(path) < lifetime) continue;
                File.Delete(path);
                removed++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return removed;
    }

    public static bool CleanupRollback(string executablePath)
    {
        var rollback = Path.GetFullPath(executablePath) + ".rollback";
        if (!File.Exists(rollback)) return false;
        try
        {
            File.Delete(rollback);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

public static class UpdateLauncher
{
    public static bool IsSingleExecutableDistribution(string executablePath, string? entryAssemblyLocation)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return false;
        if (string.IsNullOrWhiteSpace(entryAssemblyLocation)) return true;

        return PathsEqual(executablePath, entryAssemblyLocation);
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("SingleFile", "IL3000",
        Justification = "Empty Assembly.Location intentionally identifies single-file and Native AOT distributions; the existing validation accepts this value.")]
    public static void EnsureSupportedCurrentDistribution()
    {
        var executablePath = Environment.ProcessPath;
        var entryAssemblyLocation = Assembly.GetEntryAssembly()?.Location;
        if (string.IsNullOrWhiteSpace(executablePath) ||
            !IsSingleExecutableDistribution(executablePath, entryAssemblyLocation))
        {
            throw new InvalidOperationException("当前构建依赖多个文件，不能使用单 EXE 原位更新。请使用完整发布包更新。");
        }
    }

    public static void LaunchReplacement(string stagedExecutable, int engineProcessId)
    {
        EnsureSupportedCurrentDistribution();
        var target = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。");
        var staged = Path.GetFullPath(stagedExecutable);
        if (!File.Exists(staged)) throw new FileNotFoundException("找不到已暂存的更新程序。", staged);
        var updateDirectory = Path.GetDirectoryName(staged) ?? throw new InvalidOperationException("无法确定更新暂存目录。");
        UpdateStorage.EnsureAllowed(updateDirectory);

        _ = Process.Start(CreateReplacementStartInfo(staged, target, updateDirectory, engineProcessId))
            ?? throw new InvalidOperationException("无法启动更新替换进程。");
    }

    internal static ProcessStartInfo CreateReplacementStartInfo(string staged, string target, string updateDirectory, int engineProcessId)
    {
        if (engineProcessId <= 0) throw new ArgumentOutOfRangeException(nameof(engineProcessId));
        var startInfo = new ProcessStartInfo(staged) { UseShellExecute = false };
        startInfo.ArgumentList.Add("--apply-update");
        startInfo.ArgumentList.Add(engineProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(target);
        startInfo.ArgumentList.Add(target + ".rollback");
        startInfo.ArgumentList.Add(updateDirectory);
        return startInfo;
    }

    private static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}

public sealed record UpdateCompletionRequest(
    int OldProcessId,
    string TargetExecutable,
    string BackupExecutable,
    string UpdateDirectory,
    string StagedExecutable);

public static class UpdateCompletionService
{
    internal static readonly TimeSpan EngineExitTimeout = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan ReplacementRetryTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ReplacementRetryInterval = TimeSpan.FromMilliseconds(500);
    public static bool IsRequested(IReadOnlyList<string> arguments) =>
        arguments.Count > 0 &&
        arguments[0].Equals("--apply-update", StringComparison.OrdinalIgnoreCase);

    public static bool TryParseArguments(
        IReadOnlyList<string> arguments,
        string stagedExecutable,
        out UpdateCompletionRequest? request)
    {
        request = null;
        if (arguments.Count != 5 ||
            !IsRequested(arguments) ||
            !int.TryParse(arguments[1], out var processId) ||
            processId <= 0)
        {
            return false;
        }

        try
        {
            var staged = Path.GetFullPath(stagedExecutable);
            var target = Path.GetFullPath(arguments[2]);
            var backup = Path.GetFullPath(arguments[3]);
            var updateDirectory = Path.GetFullPath(arguments[4]);
            UpdateStorage.EnsureAllowed(updateDirectory);

            if (!File.Exists(staged) ||
                !File.Exists(target) ||
                !Path.GetFileName(target).Equals("MuseRAM.exe", StringComparison.OrdinalIgnoreCase) ||
                !PathsEqual(backup, target + ".rollback") ||
                PathsEqual(staged, target) ||
                !IsWithinDirectory(staged, updateDirectory))
            {
                return false;
            }

            request = new UpdateCompletionRequest(processId, target, backup, updateDirectory, staged);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> TryCompleteAsync(IReadOnlyList<string> arguments)
    {
        var staged = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定更新程序路径。");
        if (!TryParseArguments(arguments, staged, out var request) || request is null) return false;

        await CompleteAsync(request, target =>
        {
            _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })
                ?? throw new InvalidOperationException("更新后无法重新启动 MuseRAM。");
        }, new UpdateCompletionOperations()).ConfigureAwait(false);
        return true;
    }

    internal static async Task CompleteAsync(UpdateCompletionRequest request, Action<string> restart, UpdateCompletionOperations operations)
    {
        operations.Log(request, $"Waiting for engine PID {request.OldProcessId}; timeout={EngineExitTimeout.TotalSeconds}s.");
        try
        {
            await operations.WaitForExitAsync(request.OldProcessId, EngineExitTimeout).ConfigureAwait(false);
            operations.Log(request, "Engine exited; starting replacement.");
            await ReplaceAndRestartAsync(request, restart, operations).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            operations.Log(request, $"Update failed: {exception}");
            throw;
        }
    }

    public static void ReplaceAndRestart(UpdateCompletionRequest request, Action<string> restart)
        => ReplaceAndRestartAsync(request, restart, new UpdateCompletionOperations()).GetAwaiter().GetResult();

    internal static async Task ReplaceAndRestartAsync(UpdateCompletionRequest request, Action<string> restart, UpdateCompletionOperations operations)
    {
        ArgumentNullException.ThrowIfNull(restart);
        var replacement = request.TargetExecutable + ".new";
        try
        {
            operations.Copy(request.StagedExecutable, replacement);
            var started = operations.Timestamp;
            while (true)
            {
                try
                {
                    operations.Replace(replacement, request.TargetExecutable, request.BackupExecutable);
                    break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (operations.ElapsedSince(started) >= ReplacementRetryTimeout) throw;
                    operations.Log(request, $"Replacement busy ({exception.GetType().Name}); retry in 500ms.");
                    await operations.DelayAsync(ReplacementRetryInterval).ConfigureAwait(false);
                }
            }
            operations.Log(request, "Replacement succeeded; restarting without arguments.");
            restart(request.TargetExecutable);
            operations.Log(request, "Restart launched.");
        }
        catch (Exception exception)
        {
            operations.Log(request, $"Replacement/restart failed; attempting rollback: {exception}");
            if (operations.Exists(request.BackupExecutable))
            {
                operations.Copy(request.BackupExecutable, replacement);
                operations.Replace(replacement, request.TargetExecutable, null);
                operations.Log(request, "Rollback completed.");
            }
            throw;
        }
        finally
        {
            if (operations.Exists(replacement)) operations.Delete(replacement);
        }
    }

    private static bool IsWithinDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) &&
            !relative.Equals("..", StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
}

internal class UpdateCompletionOperations
{
    internal virtual async Task WaitForExitAsync(int processId, TimeSpan timeout)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; } // Already exited.
        using (process)
            await process.WaitForExitAsync().WaitAsync(timeout).ConfigureAwait(false);
    }
    internal virtual long Timestamp => Stopwatch.GetTimestamp();
    internal virtual TimeSpan ElapsedSince(long timestamp) => Stopwatch.GetElapsedTime(timestamp);
    internal virtual Task DelayAsync(TimeSpan interval) => Task.Delay(interval);
    internal virtual void Copy(string source, string target) => File.Copy(source, target, true);
    internal virtual void Replace(string source, string target, string? backup) => File.Replace(source, target, backup, true);
    internal virtual bool Exists(string path) => File.Exists(path);
    internal virtual void Delete(string path) => File.Delete(path);
    internal virtual void Log(UpdateCompletionRequest request, string message)
    {
        try
        {
            var directory = Path.Combine(Path.GetDirectoryName(request.TargetExecutable)!, "diagnostics");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "update.log"), $"{DateTimeOffset.Now:O} {message}\n");
        }
        catch { } // Update diagnostics must never prevent installation.
    }
}
