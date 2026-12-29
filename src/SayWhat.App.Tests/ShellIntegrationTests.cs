using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SayWhat.App.Menu;
using SayWhat.App.Startup;
using SayWhat.Core.Settings;
using SayWhat.Core.Windowing;
using SayWhat.Platform.Windows.Windowing;

namespace SayWhat.App.Tests;

[CollectionDefinition(nameof(ShownWindows), DisableParallelization = true)]
public sealed class ShownWindows;

[Collection(nameof(ShownWindows))]
public sealed class ShellIntegrationTests : StartupFixture
{
    [Fact]
    public void MovedAndResizedWindow_ReopensWhereItWasLeft()
    {
        var target = OnPrimary(60, 40, 640, 480);

        var reopened = StaThread.Run(() =>
        {
            var first = Launch();
            Move(first, target);
            first.Close();

            var second = Launch();
            var bounds = Bounds(second);
            second.Close();
            return bounds;
        });

        Assert.Equal(target, reopened);
    }

    [Fact]
    public void WindowClosedWhileMinimised_ReopensAtItsNormalBounds()
    {
        var target = OnPrimary(80, 60, 600, 440);

        var reopened = StaThread.Run(() =>
        {
            var first = Launch();
            Move(first, target);
            first.WindowState = WindowState.Minimized;
            first.Close();

            var second = Launch();
            var bounds = Bounds(second);
            second.Close();
            return bounds;
        });

        Assert.Equal(target, reopened);
    }

    [Fact]
    public void WindowLeftOnADisconnectedMonitor_ReopensOnTheRemainingOne()
    {
        var primary = Primary();
        var area = primary.WorkArea;
        var removed = new ScreenMonitor("removed", area with { X = area.X + area.Width }, IsPrimary: false);
        var onRemoved = new ScreenRect(removed.WorkArea.X + 100, area.Y + 50, 640, 480);

        var reopened = StaThread.Run(() =>
        {
            var started = startup.Start()!;
            new WindowPlacementService(started.State, new FixedMonitors(primary, removed), started.Diagnostics)
                .Save(onRemoved);

            var window = Launch(new FixedMonitors(primary));
            var bounds = Bounds(window);
            window.Close();
            return bounds;
        });

        Assert.Equal((640, 480), (reopened.Width, reopened.Height));
        Assert.InRange(reopened.X, area.X, area.X + area.Width - reopened.Width);
        Assert.InRange(reopened.Y, area.Y, area.Y + area.Height - reopened.Height);
    }

    [Fact]
    public void WindowShrunkAsFarAsItGoes_StopsAtTheMinimumAndReopensThere()
    {
        var origin = OnPrimary(60, 40, 1, 1);

        var (minimum, shrunk, reopened) = StaThread.Run(() =>
        {
            var first = Launch();
            var scale = PresentationSource.FromVisual(first).CompositionTarget.TransformToDevice;
            var expected = origin with
            {
                Width = (int)Math.Round(60 * scale.M11),
                Height = (int)Math.Round(60 * scale.M22),
            };
            Move(first, origin);
            var smallest = Bounds(first);
            first.Close();

            var second = Launch();
            var bounds = Bounds(second);
            second.Close();
            return (expected, smallest, bounds);
        });

        Assert.Equal(minimum, shrunk);
        Assert.Equal(minimum, reopened);
    }

    [Fact]
    public void MenuSettingsAndPlacement_SurviveQuitAndRelaunch()
    {
        var target = OnPrimary(40, 30, 700, 500);

        var (reopened, topmost, fontSize) = StaThread.Run(() =>
        {
            var first = Launch();
            ChooseInMenu(first, menu =>
            {
                ((ComboBox)menu.FindName("ThemeComboBox")).SelectedValue = ViewTheme.Light;
                ((ComboBox)menu.FindName("TextSizeComboBox")).SelectedValue = 123;
                ((CheckBox)menu.FindName("AlwaysOnTopCheckBox")).IsChecked = true;
            });
            Move(first, target);
            first.HandleShortcut(Key.Q, ModifierKeys.Control);

            var second = Launch();
            var result = (Bounds(second), second.Topmost, second.FontSize);
            second.Close();
            return result;
        });

        Assert.Equal(target, reopened);
        Assert.True(topmost);
        Assert.Equal(15.99d, fontSize);
        Assert.Equal(new ViewSettings(ViewTheme.Light, 123, AlwaysOnTop: true), startup.Start()!.Settings.View);
    }

    [Fact]
    public void UnavailableStateDatabase_OpensAtTheDefaultPlacementAndSavesNone()
    {
        var (width, height, size) = StaThread.Run(() =>
        {
            startup.Start();
            File.WriteAllText(locations.StateDatabase, "not a database");

            var first = Launch();
            Move(first, OnPrimary(60, 40, 640, 480));
            first.Close();

            var second = Launch();
            var result = (second.Width, second.Height, Bounds(second));
            second.Close();
            return result;
        });

        Assert.Equal((800d, 600d), (width, height));
        Assert.NotEqual((640, 480), (size.Width, size.Height));
        Assert.Equal("not a database", File.ReadAllText(locations.StateDatabase));
    }

    private static void ChooseInMenu(MainWindow window, Action<MenuWindow> choose)
    {
        Dispatcher.CurrentDispatcher.BeginInvoke(
            () =>
            {
                var menu = window.OwnedWindows.OfType<MenuWindow>().Single();
                try
                {
                    choose(menu);
                    ((Button)menu.FindName("OkButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                finally
                {
                    menu.Close();
                }
            },
            DispatcherPriority.ApplicationIdle);
        window.HandleShortcut(Key.M, ModifierKeys.Control);
    }

    private MainWindow Launch(IMonitorList? monitors = null)
    {
        var resources = new ResourceDictionary();
        var window = MainWindowComposition.Create(
            startup.Start()!,
            resources,
            () => false,
            monitors ?? new WindowsMonitorList());
        window.Resources.MergedDictionaries.Add(resources);
        window.ShowActivated = false;
        window.Show();
        return window;
    }

    private static ScreenMonitor Primary() => new WindowsMonitorList().Monitors().Single(monitor => monitor.IsPrimary);

    private static ScreenRect OnPrimary(int left, int top, int width, int height)
    {
        var area = Primary().WorkArea;
        return new ScreenRect(area.X + left, area.Y + top, width, height);
    }

    private static void Move(Window window, ScreenRect bounds) =>
        Assert.True(MoveWindow(new WindowInteropHelper(window).Handle, bounds.X, bounds.Y, bounds.Width, bounds.Height, false));

    private static ScreenRect Bounds(Window window)
    {
        Assert.True(GetWindowRect(new WindowInteropHelper(window).Handle, out var rect));
        return new ScreenRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private sealed class FixedMonitors(params ScreenMonitor[] monitors) : IMonitorList
    {
        public IReadOnlyList<ScreenMonitor> Monitors() => monitors;
    }
}
