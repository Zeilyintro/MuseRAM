namespace MuseRAM.Engine;

public interface IDiagnosticWriter
{
    void Info(string message);
    void Warning(string message, Exception? exception = null);
    void Error(string message, Exception? exception = null);
}
