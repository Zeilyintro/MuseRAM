using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MuseRAM.App;

// Same GDI+ operations as TrayMemoryIconController, without managed Drawing/Forms types.
internal static class NativeMemoryIcon
{
    private static readonly nuint Token = Startup();
    private const int PixelFormat = 0x26200A; // Format32bppArgb
    private static nuint Startup()
    {
        var input = new StartupInput { Version = 1 };
        Check(GdiplusStartup(out var token, ref input, 0));
        // GDI+ must outlive all icons and bitmaps. OS releases it on process termination,
        // as it does for System.Drawing's process-wide startup token.
        return token;
    }
    internal static nint CreateIcon(int percent)
    {
        var bitmap = Render(percent);
        try { Check(GdipCreateHICONFromBitmap(bitmap, out var icon)); return icon; }
        finally { GdipDisposeImage(bitmap); }
    }
    internal static uint[] RenderPixels(int percent)
    {
        var bitmap = Render(percent);
        try
        {
            var result = new uint[32 * 32];
            for (var y = 0; y < 32; y++)
                for (var x = 0; x < 32; x++) Check(GdipBitmapGetPixel(bitmap, x, y, out result[y * 32 + x]));
            return result;
        }
        finally { GdipDisposeImage(bitmap); }
    }
    private static nint Render(int percent)
    {
        GC.KeepAlive(Token);
        percent = Math.Clamp(percent, 0, 100);
        Check(GdipCreateBitmapFromScan0(32, 32, 0, PixelFormat, 0, out var bitmap));
        try
        {
            Check(GdipGetImageGraphicsContext(bitmap, out var graphics));
            try
            {
                Check(GdipGraphicsClear(graphics, 0x00FFFFFF)); // Color.Transparent
                Check(GdipSetSmoothingMode(graphics, 4)); // AntiAlias
                Check(GdipCreateSolidFill(0xFF111113, out var brush));
                try { Check(GdipFillEllipse(graphics, brush, 1, 1, 29, 29)); }
                finally { GdipDeleteBrush(brush); }
                Ring(graphics, 0xFF3F3F46, 100);
                if (percent > 0) Ring(graphics, 0xFF7C9CEB, percent);
                DrawNumber(graphics, percent);
            }
            finally { GdipDeleteGraphics(graphics); }
            return bitmap;
        }
        catch { GdipDisposeImage(bitmap); throw; }
    }
    private static void Ring(nint graphics, uint color, int percent)
    {
        Check(GdipCreatePen1(color, 2.5f, 0, out var pen)); // Unit.World
        try
        {
            Check(GdipSetPenStartCap(pen, 2)); Check(GdipSetPenEndCap(pen, 2));
            if (percent == 100) Check(GdipDrawEllipse(graphics, pen, 2, 2, 27, 27));
            else Check(GdipDrawArc(graphics, pen, 2, 2, 27, 27, -90, percent * 3.6f));
        }
        finally { GdipDeletePen(pen); }
    }
    private static void DrawNumber(nint graphics, int percent)
    {
        Check(GdipCreateFontFamilyFromName("Segoe UI", 0, out var family));
        nint font = 0, hfont = 0, dc = 0;
        try
        {
            Check(GdipCreateFont(family, TrayMemoryIconPolicy.NumberFontPixels(percent), 1, 2, out font)); // Bold, Pixel
            var logfont = new LogFont();
            Check(GdipGetLogFontW(font, graphics, ref logfont));
            // FontCache constructs its HFONT from Font.ToLogFont; default Graphics text hint
            // maps to DEFAULT_QUALITY, not the system's ClearType setting.
            logfont.Quality = 0;
            hfont = CreateFontIndirect(ref logfont);
            if (hfont == 0) throw new Win32Exception();
            Check(GdipGetDC(graphics, out dc));
            var saved = SaveDC(dc);
            try
            {
                SelectObject(dc, hfont);
                SetTextColor(dc, 0x00FAFAFA);
                SetBkMode(dc, 1); // TRANSPARENT (Color.Empty background)
                SetTextAlign(dc, 0); // TA_LEFT | TA_TOP | TA_NOUPDATECP
                var bounds = new Rect { Right = 32, Bottom = 32 };
                var parameters = new DrawTextParameters { Size = (uint)Marshal.SizeOf<DrawTextParameters>(), TabLength = 8 };
                var text = percent.ToString();
                // NoPadding is a managed-only flag: zero left/right margins. Other flags
                // are HorizontalCenter | VerticalCenter | SingleLine | NoPrefix.
                DrawTextEx(dc, text, text.Length, ref bounds, 0x825, ref parameters);
            }
            finally { RestoreDC(dc, saved); }
        }
        finally
        {
            if (dc != 0) GdipReleaseDC(graphics, dc);
            if (hfont != 0) DeleteObject(hfont);
            if (font != 0) GdipDeleteFont(font);
            GdipDeleteFontFamily(family);
        }
    }
    private static void Check(int status) { if (status != 0) throw new ExternalException("GDI+ operation failed.", status); }
    [StructLayout(LayoutKind.Sequential)] private struct StartupInput { internal uint Version; internal nint Callback; internal int SuppressThread, SuppressCodecs; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct LogFont
    {
        internal int Height, Width, Escapement, Orientation, Weight;
        internal byte Italic, Underline, Strikeout, CharacterSet, OutPrecision, ClipPrecision, Quality, Pitch;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] internal string Face;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct DrawTextParameters { internal uint Size; internal int TabLength, LeftMargin, RightMargin; internal uint LengthDrawn; }
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdiplusStartup(out nuint token, ref StartupInput input, nint output);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan, out nint bitmap);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipGetImageGraphicsContext(nint bitmap, out nint graphics);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipGraphicsClear(nint graphics, uint color);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipSetSmoothingMode(nint graphics, int mode);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipCreateSolidFill(uint color, out nint brush);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipFillEllipse(nint graphics, nint brush, float x, float y, float width, float height);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDeleteBrush(nint brush);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipSetPenStartCap(nint pen, int cap);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipSetPenEndCap(nint pen, int cap);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDrawEllipse(nint graphics, nint pen, float x, float y, float width, float height);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDrawArc(nint graphics, nint pen, float x, float y, float width, float height, float start, float sweep);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDeletePen(nint pen);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GdipCreateFontFamilyFromName(string name, nint collection, out nint family);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipCreateFont(nint family, float size, int style, int unit, out nint font);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipGetLogFontW(nint font, nint graphics, ref LogFont logfont);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDeleteFont(nint font);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDeleteFontFamily(nint family);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipGetDC(nint graphics, out nint dc);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipReleaseDC(nint graphics, nint dc);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipDisposeImage(nint bitmap);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipCreateHICONFromBitmap(nint bitmap, out nint icon);
    [DllImport("gdiplus.dll", ExactSpelling = true)] private static extern int GdipBitmapGetPixel(nint bitmap, int x, int y, out uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFontIndirectW")] private static extern nint CreateFontIndirect(ref LogFont font);
    [DllImport("gdi32.dll")] private static extern int SaveDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool RestoreDC(nint dc, int saved);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint value);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextAlign(nint dc, uint mode);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "DrawTextExW")] private static extern int DrawTextEx(nint dc, string text, int length, ref Rect bounds, uint flags, ref DrawTextParameters parameters);
}
