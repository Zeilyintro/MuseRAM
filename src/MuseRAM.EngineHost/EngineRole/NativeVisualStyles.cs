using System.IO;
using System.Runtime.InteropServices;

namespace MuseRAM.App;

// WinForms also creates a temporary manifest when no native manifest resource is available.
// Keep comctl32 v6 active for window creation, native popup menus and the message loop.
internal sealed class NativeVisualStyles : IDisposable
{
    private nint _context;
    private nuint _cookie;
    internal NativeVisualStyles()
    {
        var path = Path.Combine(Path.GetTempPath(), "MuseRAM-theme-" + Guid.NewGuid().ToString("N") + ".manifest");
        try
        {
            File.WriteAllText(path, """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
                  <assemblyIdentity version="1.0.0.0" name="MuseRAM.Engine.Theming" type="win32"/>
                  <dependency><dependentAssembly>
                    <assemblyIdentity type="win32" name="Microsoft.Windows.Common-Controls" version="6.0.0.0" processorArchitecture="*" publicKeyToken="6595b64144ccf1df" language="*"/>
                  </dependentAssembly></dependency>
                </assembly>
                """);
            var data = new ActivationContext { Size = (uint)Marshal.SizeOf<ActivationContext>(), Source = path };
            _context = CreateActCtx(ref data);
            if (_context != -1) ActivateActCtx(_context, out _cookie);
        }
        finally { try { File.Delete(path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { } }
    }
    public void Dispose()
    {
        if (_cookie != 0) { DeactivateActCtx(0, _cookie); _cookie = 0; }
        if (_context != 0 && _context != -1) { ReleaseActCtx(_context); _context = 0; }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ActivationContext
    {
        internal uint Size, Flags;
        internal string Source;
        internal ushort Architecture, Language;
        internal nint Directory, Resource, Application, Module;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateActCtxW")] private static extern nint CreateActCtx(ref ActivationContext data);
    [DllImport("kernel32.dll")] private static extern bool ActivateActCtx(nint context, out nuint cookie);
    [DllImport("kernel32.dll")] private static extern bool DeactivateActCtx(uint flags, nuint cookie);
    [DllImport("kernel32.dll")] private static extern void ReleaseActCtx(nint context);
}
