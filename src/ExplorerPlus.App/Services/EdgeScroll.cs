namespace ExplorerPlus.App.Services;

public static class EdgeScroll
{
    private const double Zone = 40;

    /// <summary>How fast to scroll for a pointer at <paramref name="at"/> in a view: -1 (back, full speed) to 1, 0 away from the edges.</summary>
    public static double Speed(double at, double length, double offset, double scrollable)
    {
        var zone = Math.Min(Zone, length / 4);
        if (zone <= 0) return 0;
        // past the edge is still the list: its column header or a scroll bar
        if (at < zone) return offset > 0.5 ? -Math.Clamp((zone - at) / zone, 0.1, 1) : 0;
        if (at > length - zone) return offset < scrollable - 0.5 ? Math.Clamp((at - length + zone) / zone, 0.1, 1) : 0;
        return 0;
    }
}
