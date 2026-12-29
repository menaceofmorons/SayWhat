namespace SayWhat.Core.Windowing;

public sealed record ScreenMonitor(string Name, ScreenRect WorkArea, bool IsPrimary);

public interface IMonitorList
{
    IReadOnlyList<ScreenMonitor> Monitors();
}
