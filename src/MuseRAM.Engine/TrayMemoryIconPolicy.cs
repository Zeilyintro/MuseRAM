using System.Drawing;

namespace MuseRAM.App;

public static class TrayMemoryIconPolicy
{
    public static Color BackgroundColor => Color.FromArgb(255, 17, 17, 19);
    public static Color TrackColor => Color.FromArgb(255, 63, 63, 70);
    public static Color ProgressColor => Color.FromArgb(255, 124, 156, 235);
    public static Color NumberColor => Color.FromArgb(255, 250, 250, 250);

    public static int Normalize(int percent) => Math.Clamp(percent, 0, 100);

    public static bool ShouldRegenerate(int? displayedPercent, int nextPercent) =>
        displayedPercent != Normalize(nextPercent);

    public static float ProgressSweepAngle(int percent) => Normalize(percent) * 3.6f;

    // User-chosen 2026-12-07: smaller digits leave a gap inside the ring at tray size.
    public static float NumberFontPixels(int percent) => Normalize(percent) == 100 ? 10.5f : 15f;
}

