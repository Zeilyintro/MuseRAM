using System.Windows;
using Point = System.Windows.Point;

namespace MuseRAM.App;

/// <summary>
/// Keeps an open submenu open while the pointer travels toward it across sibling items (the
/// "safe triangle"). The triangle runs from an earlier pointer position to the submenu edge that
/// faces the menu; while the newest position stays inside it the pointer is heading for the
/// submenu. Pure geometry, so it is unit-tested without a window.
/// </summary>
public sealed class MenuAim
{
    /// <summary>Extra height above and below the submenu edge, so aiming at its corners still counts.</summary>
    public const double EdgeSlack = 12;
    public static readonly TimeSpan SwitchDelay = TimeSpan.FromMilliseconds(220);

    private const int HistoryLength = 4;
    private readonly List<Point> _trail = new(HistoryLength);

    public void Track(Point point)
    {
        if (_trail.Count == HistoryLength) _trail.RemoveAt(0);
        _trail.Add(point);
    }

    public void Reset() => _trail.Clear();

    /// <summary>Forgets all but the newest point (used after the pointer rests, so a resting pointer is not "heading" anywhere).</summary>
    public void Settle()
    {
        if (_trail.Count > 1) _trail.RemoveRange(0, _trail.Count - 1);
    }

    /// <summary>True while the pointer is moving toward a submenu whose facing edge is <paramref name="submenu"/>'s left or right side.</summary>
    public bool IsHeadingToward(Rect submenu, bool submenuOnRight = true)
    {
        if (_trail.Count < 2 || submenu.IsEmpty) return false;
        var apex = _trail[0];
        var current = _trail[^1];
        if (apex == current) return false;
        var edgeX = submenuOnRight ? submenu.Left : submenu.Right;
        return IsInsideTriangle(
            current,
            apex,
            new Point(edgeX, submenu.Top - EdgeSlack),
            new Point(edgeX, submenu.Bottom + EdgeSlack));
    }

    public static bool IsInsideTriangle(Point p, Point a, Point b, Point c)
    {
        static double Side(Point p1, Point p2, Point p3) =>
            (p1.X - p3.X) * (p2.Y - p3.Y) - (p2.X - p3.X) * (p1.Y - p3.Y);
        var d1 = Side(p, a, b);
        var d2 = Side(p, b, c);
        var d3 = Side(p, c, a);
        var hasNegative = d1 < 0 || d2 < 0 || d3 < 0;
        var hasPositive = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNegative && hasPositive);
    }
}
