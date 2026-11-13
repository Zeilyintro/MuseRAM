using FontFamily = System.Windows.Media.FontFamily;

namespace MuseRAM.App;

/// <summary>Interface typeface for text drawn in code; matches the window's system font stack.</summary>
public static class UiFont
{
    public const string SystemFonts = "Segoe UI, Microsoft YaHei UI";
    public const string ResourceKey = "UiFontFamily";

    public static FontFamily Family { get; } = new(SystemFonts);
}
