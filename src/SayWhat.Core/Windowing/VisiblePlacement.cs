namespace SayWhat.Core.Windowing;

internal static class VisiblePlacement
{
    // TUNE: enough of the top of the window left on a screen to see it and Alt+drag it back.
    private const int TopStripHeight = 32;
    private const int MinimumVisibleWidth = 100;
    private const int MinimumVisibleHeight = 16;

    public static WindowPlacement Fit(WindowPlacement saved, IReadOnlyList<ScreenMonitor> monitors)
    {
        var savedMonitor = monitors.FirstOrDefault(monitor => monitor.Name == saved.Monitor);
        if (monitors.Any(monitor => ShowsTopStrip(saved.Bounds, monitor.WorkArea)))
        {
            return savedMonitor is null ? saved with { Monitor = Holding(saved.Bounds, monitors).Name } : saved;
        }

        var target = savedMonitor ?? Primary(monitors);
        return new WindowPlacement(MoveInside(saved.Bounds, target.WorkArea), target.Name);
    }

    public static ScreenMonitor Holding(ScreenRect bounds, IReadOnlyList<ScreenMonitor> monitors)
    {
        var best = monitors.MaxBy(monitor => OverlapArea(bounds, monitor.WorkArea))!;
        return OverlapArea(bounds, best.WorkArea) > 0 ? best : Primary(monitors);
    }

    private static ScreenMonitor Primary(IReadOnlyList<ScreenMonitor> monitors) =>
        monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors[0];

    private static bool ShowsTopStrip(ScreenRect bounds, ScreenRect area)
    {
        var topStrip = bounds with { Height = Math.Min(bounds.Height, TopStripHeight) };
        return Overlap(topStrip.X, topStrip.Width, area.X, area.Width) >= Math.Min(bounds.Width, MinimumVisibleWidth)
            && Overlap(topStrip.Y, topStrip.Height, area.Y, area.Height) >= Math.Min(bounds.Height, MinimumVisibleHeight);
    }

    private static long OverlapArea(ScreenRect bounds, ScreenRect area) =>
        Overlap(bounds.X, bounds.Width, area.X, area.Width) * Overlap(bounds.Y, bounds.Height, area.Y, area.Height);

    private static long Overlap(int start, int length, int otherStart, int otherLength) =>
        Math.Max(0, Math.Min((long)start + length, (long)otherStart + otherLength) - Math.Max(start, otherStart));

    private static ScreenRect MoveInside(ScreenRect bounds, ScreenRect area)
    {
        var width = Math.Min(bounds.Width, area.Width);
        var height = Math.Min(bounds.Height, area.Height);
        return new ScreenRect(
            Math.Clamp(bounds.X, area.X, area.X + area.Width - width),
            Math.Clamp(bounds.Y, area.Y, area.Y + area.Height - height),
            width,
            height);
    }
}
