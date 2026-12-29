using SayWhat.Core.Diagnostics;
using SayWhat.Core.Storage;
using SayWhat.Core.Windowing;
using SayWhat.Platform.Windows.Windowing;

namespace SayWhat.Tests.Windowing;

public sealed class WindowPlacementTests : IDisposable
{
    private static readonly ScreenMonitor Main = new("main", new ScreenRect(0, 0, 1920, 1040), IsPrimary: true);
    private static readonly ScreenMonitor Left = new("left", new ScreenRect(-1280, 0, 1280, 1000), IsPrimary: false);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-window-").FullName;
    private readonly StubMonitors monitors = new(Main, Left);
    private readonly DiagnosticsLog diagnostics;

    public WindowPlacementTests() => diagnostics = new DiagnosticsLog(root, TimeSpan.FromDays(1));

    private string DatabasePath => Path.Combine(root, "state.db");

    public void Dispose()
    {
        diagnostics.Flush();
        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData(100, 50, 800, 600, "main")]
    [InlineData(-1200, 20, 640, 480, "left")]
    [InlineData(-200, 100, 800, 600, "main")]
    public void Load_ReturnsTheSavedPositionSizeAndMonitor(int x, int y, int width, int height, string monitor)
    {
        var bounds = new ScreenRect(x, y, width, height);

        Service().Save(bounds);

        Assert.Equal(new WindowPlacement(bounds, monitor), Service().Load());
    }

    [Fact]
    public void Load_ReturnsTheLatestSave()
    {
        var service = Service();
        service.Save(new ScreenRect(10, 10, 800, 600));
        service.Save(new ScreenRect(20, 30, 900, 700));

        Assert.Equal(new ScreenRect(20, 30, 900, 700), service.Load()!.Bounds);
    }

    [Fact]
    public void Load_WithNothingSavedReturnsNoPlacement()
    {
        Assert.Null(Service().Load());
    }

    [Theory]
    [InlineData(0, 600)]
    [InlineData(800, -1)]
    public void Save_IgnoresAnEmptyWindow(int width, int height)
    {
        Service().Save(new ScreenRect(0, 0, width, height));

        Assert.Null(Service().Load());
    }

    [Fact]
    public void Load_RemovedMonitorMovesTheWindowOntoThePrimaryMonitor()
    {
        Service().Save(new ScreenRect(-1200, 20, 640, 480));
        monitors.Current = [Main];

        Assert.Equal(new WindowPlacement(new ScreenRect(0, 20, 640, 480), "main"), Service().Load());
    }

    [Fact]
    public void Load_RemovedMonitorKeepsAStillVisiblePosition()
    {
        Service().Save(new ScreenRect(100, 50, 800, 600));
        monitors.Current = [Main with { Name = "renamed" }];

        Assert.Equal(new WindowPlacement(new ScreenRect(100, 50, 800, 600), "renamed"), Service().Load());
    }

    [Theory]
    [InlineData(5000, 100, 800, 600, 1120, 100)]
    [InlineData(100, 5000, 800, 600, 100, 440)]
    [InlineData(1900, 100, 800, 600, 1120, 100)]
    [InlineData(100, -200, 800, 600, 100, 0)]
    [InlineData(100, 1030, 800, 600, 100, 440)]
    [InlineData(int.MaxValue, int.MinValue, 800, 600, 1120, 0)]
    public void Load_OffScreenPositionIsMovedOntoTheScreen(int x, int y, int width, int height, int movedX, int movedY)
    {
        Service().Save(new ScreenRect(x, y, width, height));

        Assert.Equal(new WindowPlacement(new ScreenRect(movedX, movedY, width, height), "main"), Service().Load());
    }

    [Fact]
    public void Load_OffScreenWindowStaysOnItsMonitorAndShrinksToFit()
    {
        Service().Save(new ScreenRect(-1200, 20, 1000, 1200));
        monitors.Current = [Main, Left with { WorkArea = new ScreenRect(-800, 1100, 800, 600) }];

        Assert.Equal(new WindowPlacement(new ScreenRect(-800, 1100, 800, 600), "left"), Service().Load());
    }

    [Theory]
    [InlineData(100, 50, 100, 50)]
    [InlineData(1860, 980, 1860, 980)]
    [InlineData(1861, 50, 1860, 50)]
    [InlineData(100, 1025, 100, 980)]
    public void Load_SmallestWindowIsKeptOnlyWhileItsFullWidthIsOnScreen(int x, int y, int loadedX, int loadedY)
    {
        monitors.Current = [Main];
        Service().Save(new ScreenRect(x, y, 60, 60));

        Assert.Equal(new ScreenRect(loadedX, loadedY, 60, 60), Service().Load()!.Bounds);
    }

    [Fact]
    public void Load_WithNoMonitorsReturnsNoPlacement()
    {
        Service().Save(new ScreenRect(100, 50, 800, 600));
        monitors.Current = [];

        Assert.Null(Service().Load());
    }

    [Fact]
    public void NoDatabase_SavesNothingAndReturnsNoPlacement()
    {
        var service = new WindowPlacementService(null, monitors, diagnostics);

        service.Save(new ScreenRect(100, 50, 800, 600));

        Assert.Null(service.Load());
        Assert.False(File.Exists(DatabasePath));
    }

    [Fact]
    public void UnusableDatabase_IsRecordedAndGivesNoPlacement()
    {
        var database = StateDatabase.Open(DatabasePath);
        File.WriteAllText(DatabasePath, "not a database, only some text long enough to be read as a page header");
        var service = new WindowPlacementService(database, monitors, diagnostics);

        service.Save(new ScreenRect(100, 50, 800, 600));

        Assert.Null(service.Load());
        diagnostics.Flush();
        Assert.Contains("WindowPlacementService: SqliteException", File.ReadAllText(diagnostics.FilePath));
    }

    [Fact]
    public void WindowsMonitorList_ReportsOnePrimaryMonitorWithAWorkArea()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only");

        var screens = new WindowsMonitorList().Monitors();

        Assert.Single(screens, screen => screen.IsPrimary);
        Assert.All(screens, screen =>
        {
            Assert.NotEmpty(screen.Name);
            Assert.True(screen.WorkArea.Width > 0 && screen.WorkArea.Height > 0);
        });
    }

    private WindowPlacementService Service() => new(StateDatabase.Open(DatabasePath), monitors, diagnostics);

    private sealed class StubMonitors(params ScreenMonitor[] screens) : IMonitorList
    {
        public IReadOnlyList<ScreenMonitor> Current { get; set; } = screens;

        public IReadOnlyList<ScreenMonitor> Monitors() => Current;
    }
}
