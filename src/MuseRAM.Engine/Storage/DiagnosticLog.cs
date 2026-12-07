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
    private readonly object _gate = new();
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

    public void Delete()
    {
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
        if (_isEnabled is not null && !_isEnabled()) return;
        try
        {
            lock (_gate)
            {
                var directory = Path.GetDirectoryName(_path)!;
                Directory.CreateDirectory(directory);
                RotateIfNeeded();
                var safeMessage = SingleLine(message);
                var exceptionText = remoteExceptionText ?? (exception is null
                    ? string.Empty
                    : $" | {exception.GetType().Name}: {SingleLine(exception.Message)}");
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
