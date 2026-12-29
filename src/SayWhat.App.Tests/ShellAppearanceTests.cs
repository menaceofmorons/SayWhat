using System.IO;
using System.Windows;
using System.Windows.Media;
using SayWhat.App.Shell;
using SayWhat.App.Theme;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Settings;
using SayWhat.Platform.Windows.LogIngest;
using SayWhat.Platform.Windows.Storage;

namespace SayWhat.App.Tests;

public sealed class ShellAppearanceTests : IDisposable
{
    private static readonly Color DarkBackground = Color.FromRgb(0x1E, 0x1E, 0x1E);
    private static readonly Color LightBackground = Color.FromRgb(0xF5, 0xF5, 0xF5);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-appearance-").FullName;
    private readonly ResourceDictionary resources = new();
    private readonly SettingsService service;
    private readonly AppSettings initial;
    private readonly DiagnosticsLog diagnostics;

    public ShellAppearanceTests()
    {
        var documents = Path.Combine(root, "Documents");
        var locations = new WindowsDataLocations(() => Path.Combine(root, "Local"), () => documents);
        service = new SettingsService(locations, new WindowsEveLogFolder(() => documents), new FixedLanguage());
        initial = service.LoadOrCreate();
        diagnostics = new DiagnosticsLog(Path.Combine(root, "diagnostics"), TimeSpan.FromDays(1));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData(ViewTheme.Dark, true, ViewTheme.Dark)]
    [InlineData(ViewTheme.Light, false, ViewTheme.Light)]
    [InlineData(ViewTheme.FollowWindows, true, ViewTheme.Light)]
    [InlineData(ViewTheme.FollowWindows, false, ViewTheme.Dark)]
    public void Theme_ResolvesAgainstTheWindowsSetting(ViewTheme requested, bool windowsLight, ViewTheme expected) =>
        Assert.Equal(expected, ThemeResolver.Resolve(requested, windowsLight));

    [Theory]
    [InlineData(ViewTheme.Dark, true, false)]
    [InlineData(ViewTheme.Light, false, true)]
    [InlineData(ViewTheme.FollowWindows, true, true)]
    [InlineData(ViewTheme.FollowWindows, false, false)]
    public void Theme_LoadsTheResolvedBrushes(ViewTheme theme, bool windowsLight, bool light)
    {
        var appearance = Appearance(windowsLight);

        appearance.Preview(initial.View with { Theme = theme });

        Assert.Equal(light ? LightBackground : DarkBackground, Background());
        Assert.Single(resources.MergedDictionaries);
    }

    [Fact]
    public void ControlStyles_Load()
    {
        var styles = StaThread.Run(() => ((ResourceDictionary)Application.LoadComponent(
            new Uri("/SayWhat;component/Theme/ChromeStyles.xaml", UriKind.Relative))).Count);

        Assert.True(styles > 0);
    }

    [Fact]
    public void TextSizeSteps_AreTheFourKillRightSizes()
    {
        Assert.Equal([69, 85, 100, 123], TextSizeSteps.Percentages);
        Assert.Contains(SettingsDefaults.TextSizePercent, TextSizeSteps.Percentages);
    }

    [Theory]
    [InlineData(69, 85, 69)]
    [InlineData(85, 100, 69)]
    [InlineData(100, 123, 85)]
    [InlineData(123, 123, 100)]
    [InlineData(90, 100, 85)]
    [InlineData(50, 69, 50)]
    [InlineData(200, 200, 123)]
    public void TextSizeSteps_MoveToTheNeighbouringStep(int percent, int larger, int smaller)
    {
        Assert.Equal(larger, TextSizeSteps.Larger(percent));
        Assert.Equal(smaller, TextSizeSteps.Smaller(percent));
    }

    [Theory]
    [InlineData(69, 8.97)]
    [InlineData(85, 11.05)]
    [InlineData(100, 13)]
    [InlineData(123, 15.99)]
    [InlineData(200, 26)]
    [InlineData(int.MaxValue, 35791)]
    public void TextSize_ScalesTheFontSize(int percent, double expected)
    {
        Appearance().Preview(initial.View with { TextSizePercent = percent });

        Assert.Equal(expected, (double)resources[ShellAppearance.FontSizeKey], 6);
    }

    [Theory]
    [InlineData(ViewTheme.Light, 69, true)]
    [InlineData(ViewTheme.FollowWindows, 123, false)]
    public void Apply_SavesValuesThatSurviveARestart(ViewTheme theme, int percent, bool alwaysOnTop)
    {
        var view = new ViewSettings(theme, percent, alwaysOnTop);

        Assert.True(Appearance().Apply(view));

        var reloaded = service.Load();
        Assert.Equal(view, reloaded.View);
        Assert.Equal(initial.General, reloaded.General);
        Assert.Equal(view, new ShellAppearance(reloaded, service.Save, new ResourceDictionary(), () => false, diagnostics).Shown);
    }

    [Fact]
    public void Preview_IsNotSavedAndRevertPutsTheSavedViewBack()
    {
        var appearance = Appearance();
        var shown = new List<ViewSettings>();
        appearance.Changed += shown.Add;
        var view = new ViewSettings(ViewTheme.Light, 123, AlwaysOnTop: true);

        appearance.Preview(view);

        Assert.Equal(initial.View, service.Load().View);
        Assert.Equal(initial.View, appearance.Saved);
        Assert.Equal(view, appearance.Shown);

        appearance.Revert();

        Assert.Equal(initial.View, appearance.Shown);
        Assert.Equal(DarkBackground, Background());
        Assert.Equal([view, initial.View], shown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_KeepsTheViewAndRecordsAFailedSave(bool accessDenied)
    {
        var appearance = new ShellAppearance(
            initial,
            _ => throw (accessDenied ? new UnauthorizedAccessException() : new IOException()),
            resources,
            () => false,
            diagnostics);
        var view = initial.View with { Theme = ViewTheme.Light };

        Assert.False(appearance.Apply(view));

        Assert.Equal(view, appearance.Shown);
        Assert.Equal(initial.View, appearance.Saved);
        var recorded = string.Concat(Directory.GetFiles(Path.Combine(root, "diagnostics")).Select(File.ReadAllText));
        Assert.Contains(nameof(ShellAppearance), recorded);
    }

    private ShellAppearance Appearance(bool windowsLight = false) =>
        new(initial, service.Save, resources, () => windowsLight, diagnostics);

    private Color Background() => ((SolidColorBrush)resources["Brush.Window.Background"]).Color;
}
