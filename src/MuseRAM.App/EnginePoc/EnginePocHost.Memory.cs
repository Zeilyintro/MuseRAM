using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace MuseRAM.App;

internal sealed partial class EnginePocHost
{
    internal static string MemoryRecordPath => Path.Combine(AppDataPaths.RootDirectory, "engine-poc-memory.csv");
    internal static string AssembliesPath => Path.Combine(AppDataPaths.RootDirectory, "engine-poc-assemblies.txt");

    private void WriteMemoryRecord()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            var names = assemblies.Select(assembly => assembly.GetName().Name).ToHashSet(StringComparer.Ordinal);
            string Loaded(string name) => names.Contains(name) ? "是" : "否";
            var values = new[]
            {
                DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
                Stopwatch.GetElapsedTime(_sessionStartedTimestamp).TotalMinutes.ToString("0.000", CultureInfo.InvariantCulture),
                _engine.ProcessSampler.LastSelfPrivateWorkingSetBytes.ToString(CultureInfo.InvariantCulture),
                process.WorkingSet64.ToString(CultureInfo.InvariantCulture),
                process.PrivateMemorySize64.ToString(CultureInfo.InvariantCulture),
                GC.GetTotalMemory(false).ToString(CultureInfo.InvariantCulture),
                process.Threads.Count.ToString(CultureInfo.InvariantCulture),
                process.HandleCount.ToString(CultureInfo.InvariantCulture),
                Loaded("PresentationFramework"), Loaded("PresentationCore"), Loaded("WindowsBase"),
                assemblies.Length.ToString(CultureInfo.InvariantCulture)
            };
            var header = !File.Exists(MemoryRecordPath) || new FileInfo(MemoryRecordPath).Length == 0
                ? "时间,运行分钟,自身私有工作集字节,工作集字节,私有字节,托管堆字节,线程数,句柄数,PresentationFramework,PresentationCore,WindowsBase,程序集总数\n"
                : string.Empty;
            File.AppendAllText(MemoryRecordPath, header + string.Join(",", values) + "\n", new UTF8Encoding(false));
        }
        catch (Exception exception) { new DiagnosticLog().Warning("Engine PoC memory record failed.", exception); }
    }

    private void WriteAssemblies()
    {
        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.FullName ?? assembly.GetName().Name ?? "unknown")
                .OrderBy(name => name, StringComparer.Ordinal);
            File.WriteAllText(AssembliesPath, $"{DateTimeOffset.Now:O}\n" + string.Join("\n", assemblies) + "\n", new UTF8Encoding(false));
        }
        catch (Exception exception) { new DiagnosticLog().Warning("Engine PoC assembly record failed.", exception); }
    }

    private void OpenMemoryRecord()
    {
        try
        {
            // Make the menu usable during the first minute too.
            if (!File.Exists(MemoryRecordPath)) WriteMemoryRecord();
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add("/select,");
            start.ArgumentList.Add(MemoryRecordPath);
            using var process = Process.Start(start);
        }
        catch (Exception exception) { Log.Warning("Engine PoC memory record could not be opened.", exception); }
    }
}
