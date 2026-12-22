using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MuseRAM.Core;

namespace MuseRAM.Engine;

public class DiagnosticLog : IDiagnosticWriter
{
    private const long MaximumBytes = 2L * 1024 * 1024;
    public const int MaximumRecentEntries = 200;
    public const int MaximumRecentEntryLength = 500;
    private readonly object _gate = new();
    // Warnings and errors only, in memory only and also with diagnostics off, so that a problem report
    // the user writes has something to attach. Never leaves the process unless the user submits it.
    private readonly Queue<string> _recent = new();
    private readonly string _path;
    private readonly Func<bool>? _isEnabled;

    public DiagnosticLog(string? path = null, Func<bool>? isEnabled = null)
    {
        _path = path ?? AppDataPaths.DiagnosticLogFile;
        _isEnabled = isEnabled;
    }

    public string LogFile => _path;

    public virtual void Info(string message) => Write("INFO", message, null);
    public virtual void Warning(string message, Exception? exception = null) => Write("WARN", message, exception);
    public virtual void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    public string[] RecentEntries()
    {
        lock (_recent) return _recent.ToArray();
    }

    public void Delete()
    {
        lock (_recent) _recent.Clear();
        lock (_gate)
        {
            if (File.Exists(_path)) File.Delete(_path);
            var previousPath = _path + ".previous";
            if (File.Exists(previousPath)) File.Delete(previousPath);
        }
    }

    internal void WriteUiLog(Protocol.UiLogCommand command) => Write(command.Level switch
    {
        Protocol.UiLogLevel.Info => "INFO", Protocol.UiLogLevel.Warning => "WARN", _ => "ERROR"
    }, command.Message, null, command.ExceptionType is null ? null :
        $" | {command.ExceptionType}: {SingleLine(command.ExceptionMessage ?? string.Empty)}");

    private void Write(string level, string message, Exception? exception, string? remoteExceptionText = null)
    {
        var exceptionText = remoteExceptionText ?? (exception is null
            ? string.Empty
            : $" | {exception.GetType().Name}: {SingleLine(exception.Message)}");
        if (level != "INFO") Remember($"{DateTimeOffset.Now:MM-dd HH:mm:ss} [{level}] {SingleLine(message)}{exceptionText}");
        if (_isEnabled is not null && !_isEnabled()) return;
        try
        {
            lock (_gate)
            {
                var directory = Path.GetDirectoryName(_path)!;
                Directory.CreateDirectory(directory);
                RotateIfNeeded();
                var safeMessage = SingleLine(message);
                File.AppendAllText(
                    _path,
                    $"{DateTimeOffset.Now:O} [{level}] {safeMessage}{exceptionText}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must not interrupt monitoring or optimization.
        }
    }

    private void Remember(string entry)
    {
        if (entry.Length > MaximumRecentEntryLength) entry = entry[..MaximumRecentEntryLength];
        lock (_recent)
        {
            if (_recent.Count >= MaximumRecentEntries) _ = _recent.Dequeue();
            _recent.Enqueue(entry);
        }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(_path) || new FileInfo(_path).Length < MaximumBytes) return;
        File.Move(_path, _path + ".previous", true);
    }

    private static string SingleLine(string value) => value
        .Replace('\r', ' ')
        .Replace('\n', ' ')
        .Trim();
}
