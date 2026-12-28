using System.IO;
using System.Text.Json.Nodes;
using SayWhat.App.Startup;
using SayWhat.Platform.Windows.LogIngest;
using SayWhat.Platform.Windows.Storage;

namespace SayWhat.App.Tests;

public sealed class StartupIntegrationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("saywhat-integration-").FullName;
    private readonly RecordingDialog dialog = new();
    private readonly SteppingClock clock = new();
    private readonly WindowsDataLocations locations;
    private readonly AppStartup startup;

    public StartupIntegrationTests()
    {
        var localData = Path.Combine(root, "Local");
        var documents = Path.Combine(root, "Documents");
        locations = new WindowsDataLocations(() => localData, () => documents);
        startup = new AppStartup(
            locations,
            new WindowsEveLogFolder(() => documents),
            new FixedLanguage(),
            dialog,
            clock);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void HandEditedLogFolderAndCleanUpAge_GovernTheNextLaunch()
    {
        var first = startup.Start()!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Reports")).FullName;
        var settings = JsonNode.Parse(File.ReadAllText(locations.SettingsFile))!;
        settings["general"]!["sayWhatLogFolder"] = folder;
        settings["thresholds"]!["diagnosticsCleanUpAge"] = 2;
        File.WriteAllText(locations.SettingsFile, settings.ToJsonString());
        Seed(folder, "SayWhat_Diagnostics_20261225_120000.txt");
        var recent = Seed(folder, "SayWhat_Diagnostics_20261227_120000.txt");
        var sessionLog = Seed(folder, "SayWhat_Local_20261201_120000.txt");
        clock.Advance(TimeSpan.FromMinutes(5));

        var second = startup.Start()!;

        Assert.Equal(folder, Path.GetDirectoryName(second.Diagnostics.FilePath));
        Assert.Equal(
            new[] { recent, sessionLog, second.Diagnostics.FilePath }.Order(),
            Directory.GetFiles(folder).Order());
        Assert.Equal([first.Diagnostics.FilePath], Directory.GetFiles(locations.DefaultLogFolder));
    }

    [Theory]
    [InlineData("\"targetLanguage\"", "\"targetLanguage\": en,", "\"targetLanguage\"", "general.targetLanguage")]
    [InlineData("\"targetLanguage\"", "\"targetLanguage\": \"en\", \"surprise\": 1,", "\"targetLanguage\"", "general.surprise")]
    [InlineData("\"shipNameLanguage\"", "", "\"general\"", "general.shipNameLanguage")]
    public void UnreadableSettings_StopStartUpAndLeaveTheFileAsItWas(
        string edited, string replacement, string reported, string field)
    {
        startup.Start();
        Directory.Delete(locations.DefaultLogFolder, recursive: true);
        File.Delete(locations.StateDatabase);
        var lines = File.ReadAllLines(locations.SettingsFile);
        var reportedLine = Array.FindIndex(lines, line => line.Contains(reported)) + 1;
        lines[Array.FindIndex(lines, line => line.Contains(edited))] = replacement;
        File.WriteAllLines(locations.SettingsFile, lines);
        var written = File.ReadAllBytes(locations.SettingsFile);

        var started = startup.Start();

        Assert.Null(started);
        var (_, message) = Assert.Single(dialog.Errors);
        Assert.Contains($"Line: {reportedLine}{Environment.NewLine}", message.ReplaceLineEndings());
        Assert.Contains($"Field: {field}{Environment.NewLine}", message.ReplaceLineEndings());
        Assert.Equal(written, File.ReadAllBytes(locations.SettingsFile));
        Assert.Equal([locations.SettingsFile], Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    private static string Seed(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, string.Empty);
        return path;
    }
}
