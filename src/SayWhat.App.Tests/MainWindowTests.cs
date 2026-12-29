using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SayWhat.App.Resources;
using SayWhat.App.Shell;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Settings;

namespace SayWhat.App.Tests;

public sealed class MainWindowTests : IDisposable
{
    private readonly string root = System.IO.Directory.CreateTempSubdirectory("saywhat-window-").FullName;

    public void Dispose() => System.IO.Directory.Delete(root, recursive: true);

    [Fact]
    public void Title_ComesFromTheResourceFile()
    {
        var title = StaThread.Run(() => new MainWindow(Appearance(new ResourceDictionary())).Title);

        Assert.Equal("SayWhat", Strings.MainWindowTitle);
        Assert.Equal(Strings.MainWindowTitle, title);
    }

    [Fact]
    public void Window_IsBorderlessResizableAndOpaque()
    {
        var (style, resize, transparency) = StaThread.Run(() =>
        {
            var window = new MainWindow(Appearance(new ResourceDictionary()));
            return (window.WindowStyle, window.ResizeMode, window.AllowsTransparency);
        });

        Assert.Equal(WindowStyle.None, style);
        Assert.Equal(ResizeMode.CanResize, resize);
        Assert.False(transparency);
    }

    [Fact]
    public void Window_FollowsViewChangesWithoutReopening()
    {
        var seen = StaThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var appearance = Appearance(resources);
            var window = new MainWindow(appearance);
            window.Resources.MergedDictionaries.Add(resources);
            var before = (window.Topmost, window.FontSize, Colour(window.Background));

            appearance.Preview(new ViewSettings(ViewTheme.Light, 123, AlwaysOnTop: true));

            return (before, after: (window.Topmost, window.FontSize, Colour(window.Background)));
        });

        Assert.Equal((false, 13d, Color.FromRgb(0x1E, 0x1E, 0x1E)), seen.before);
        Assert.Equal((true, 15.99d, Color.FromRgb(0xF5, 0xF5, 0xF5)), seen.after);
    }

    [Theory]
    [InlineData(69, 8.97)]
    [InlineData(123, 15.99)]
    public void WindowContent_TakesTheTextSize(int percent, double expected)
    {
        var (before, after) = StaThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var appearance = Appearance(resources);
            var content = new TextBlock();
            var window = new MainWindow(appearance) { Content = content };
            window.Resources.MergedDictionaries.Add(resources);
            var initial = content.FontSize;

            appearance.Preview(appearance.Shown with { TextSizePercent = percent });

            return (initial, content.FontSize);
        });

        Assert.Equal(13d, before);
        Assert.Equal(expected, after, 6);
    }

    private static Color Colour(Brush brush) => ((SolidColorBrush)brush).Color;

    private ShellAppearance Appearance(ResourceDictionary resources) => new(
        SettingsDefaults.FirstRun("en", root, System.IO.Path.Combine(root, "logs"), System.IO.Path.Combine(root, "models")),
        _ => { },
        resources,
        () => false,
        new DiagnosticsLog(root, TimeSpan.FromDays(1)));
}
