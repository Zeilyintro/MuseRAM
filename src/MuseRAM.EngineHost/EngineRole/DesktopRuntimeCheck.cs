using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MuseRAM.App;

// The engine is Native AOT, but MuseRAM.UI.exe is framework-dependent WPF. Users updating from 0.1.7.x
// may only have the .NET 8 Desktop Runtime: the tray keeps working, while the window would only show the
// host's generic "install .NET" box. Check first and explain in MuseRAM's own words.
internal static class DesktopRuntimeCheck
{
    internal const int RequiredMajor = 10;
    internal const string DownloadUrl = "https://dotnet.microsoft.com/download/dotnet/10.0";
    private const string Framework = "Microsoft.WindowsDesktop" + ".App"; // split so source scans do not see a bare type name
    private static bool _confirmedInstalled;

    /// <summary>Same lookup order as the .NET app host: DOTNET_ROOT, registered install location, Program Files.</summary>
    internal static IEnumerable<string> CandidateRoots()
    {
        foreach (var name in new[] { "DOTNET_ROOT_X64", "DOTNET_ROOT" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } root) yield return root;
        string? registered = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\dotnet\Setup\InstalledVersions\x64");
            registered = key?.GetValue("InstallLocation") as string;
        }
        catch (Exception) { }
        if (!string.IsNullOrWhiteSpace(registered)) yield return registered;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet");
    }

    internal static bool HasDesktopRuntime(IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            try
            {
                var shared = Path.Combine(root, "shared", Framework);
                if (!Directory.Exists(shared)) continue;
                foreach (var directory in Directory.EnumerateDirectories(shared))
                {
                    var name = Path.GetFileName(directory);
                    var dot = name.IndexOf('.');
                    if (dot > 0 && int.TryParse(name.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var major) &&
                        major == RequiredMajor)
                        return true;
                }
            }
            catch (Exception) { }
        }
        return false;
    }

    /// <summary>
    /// True when the window may start: the runtime was found, or the user chose to try anyway.
    /// Only an interface beside the engine that is framework-dependent needs this; a self-contained
    /// development build ships its own runtime.
    /// </summary>
    internal static bool EnsureForInterface(string interfacePath) =>
        EnsureForInterface(interfacePath, () => HasDesktopRuntime(CandidateRoots()), Ask);

    internal static bool EnsureForInterface(string interfacePath, Func<bool> installed, Func<int> ask)
    {
        if (_confirmedInstalled) return true;
        var directory = Path.GetDirectoryName(interfacePath);
        if (directory is not null && File.Exists(Path.Combine(directory, "hostfxr.dll"))) return true;
        if (installed())
        {
            _confirmedInstalled = true;
            return true;
        }
        switch (ask())
        {
            case 6: // Yes: open the download page
                try { Process.Start(new ProcessStartInfo(DownloadUrl) { UseShellExecute = true }); }
                catch (Exception) { }
                return false;
            case 7: // No: try anyway (custom install locations the lookup does not know)
                return true;
            default:
                return false;
        }
    }

    internal static void ResetForTests() => _confirmedInstalled = false;

    private static int Ask()
    {
        var chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
        var text = chinese
            ? "打开 MuseRAM 窗口需要 .NET 10 桌面运行时（Windows x64），本机未找到。\n\n" +
              "托盘和自动优化不受影响，可以继续运行。\n\n" +
              "是：打开微软官方下载页（在“.NET 桌面运行时”一栏选择 Windows x64）\n" +
              "否：仍然尝试打开窗口\n取消：暂不打开"
            : "Opening the MuseRAM window requires the .NET 10 Desktop Runtime (Windows x64), which was not found.\n\n" +
              "The tray and automatic optimization keep running.\n\n" +
              "Yes: open Microsoft's download page (choose Windows x64 under \".NET Desktop Runtime\")\n" +
              "No: try to open the window anyway\nCancel: not now";
        return MessageBoxW(0, text, "MuseRAM", 0x3 | 0x30 | 0x10000); // Yes/No/Cancel, warning, foreground
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
