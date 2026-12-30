using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using SayWhat.App.Resources;
using SayWhat.App.Startup;
using SayWhat.Core.Storage;

namespace SayWhat.App.Tests;

public sealed class StartupErrorTests : StartupFixture
{
    [Fact]
    public void SettingsFileThatCannotBeRead_IsReportedAndRecorded()
    {
        startup.Start();
        Directory.Delete(locations.DefaultLogFolder, recursive: true);
        using var held = new FileStream(locations.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Null(startup.Start());

        AssertDialog(string.Format(Strings.StartupSettingsNotOpened, locations.SettingsFile));
        Assert.Contains("SettingsService: IOException", DiagnosticsText());
    }

    [Fact]
    public void SettingsFileThatCannotBeCreated_IsReportedAndRecorded()
    {
        BlockWithFile(Path.GetDirectoryName(locations.SettingsFile)!);

        Assert.Null(startup.Start());

        AssertDialog(string.Format(Strings.StartupSettingsNotCreated, locations.SettingsFile));
        Assert.Contains("SettingsService: IOException", DiagnosticsText());
    }

    [Theory]
    [InlineData("eveLogFolder")]
    [InlineData("sayWhatLogFolder")]
    [InlineData("modelFolder")]
    public void FolderSettingWithNulCharacter_IsAnInvalidValueAndRecordsNothing(string field)
    {
        SetFolder(field, Path.Combine(root, "bad\0folder"));

        Assert.Null(startup.Start());

        var (_, message) = Assert.Single(dialog.Errors);
        Assert.Contains($"Field: general.{field}", message);
        Assert.False(Directory.Exists(locations.DefaultLogFolder));
    }

    [Fact]
    public void ModelFolderThatCannotBeCreated_IsReportedAndRecorded()
    {
        var blocked = Path.Combine(root, "blocked");
        var folder = Path.Combine(blocked, "Models");
        SetFolder("modelFolder", folder);
        BlockWithFile(blocked);

        Assert.Null(startup.Start());

        AssertDialog(string.Format(Strings.StartupFailedWithPath, Strings.StartupPartModelFolder, folder));
        Assert.Contains("ModelFolder: IOException", DiagnosticsText());
    }

    [Fact]
    public void StateDatabaseHeldByAnotherProgram_IsReportedAndRecorded()
    {
        startup.Start();
        Directory.Delete(locations.DefaultLogFolder, recursive: true);
        using var held = new FileStream(locations.StateDatabase, FileMode.Open, FileAccess.Read, FileShare.None);

        Assert.Null(startup.Start());

        AssertDialog(string.Format(Strings.StartupStateDatabaseNotOpened, locations.StateDatabase));
        Assert.Contains("StateDatabase: SqliteException", DiagnosticsText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedStateDatabaseMovedAway_LetsSayWhatStartWithACleanNewOne(bool journalLeftBehind)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(locations.StateDatabase)!);
        File.WriteAllText(locations.StateDatabase, new string('x', 4096));
        startup.Start();
        File.Move(locations.StateDatabase, Path.Combine(root, "moved.db"));
        if (journalLeftBehind)
        {
            File.WriteAllBytes(locations.StateDatabase + "-journal", UnfinishedJournal());
        }

        var started = startup.Start();

        Assert.NotNull(started?.State);
        Assert.Single(dialog.Errors);
        using var connection = started.State.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'marker';";
        Assert.Equal(0L, command.ExecuteScalar());
    }

    [Fact]
    public void MainWindowThatFailsToOpen_IsReportedAndRecorded()
    {
        var diagnostics = startup.Start()!.Diagnostics;
        using var handlers = new UnhandledExceptions(Dispatcher.CurrentDispatcher, diagnostics);

        var opened = startup.TryOpenWindow(handlers, () => throw new InvalidOperationException("secret text"));

        Assert.False(opened);
        AssertDialog(string.Format(Strings.StartupFailed, Strings.StartupPartMainWindow));
        Assert.Contains("InvalidOperationException", DiagnosticsText());
    }

    [Fact]
    public void MainWindowThatOpens_ShowsNoDialog()
    {
        var diagnostics = startup.Start()!.Diagnostics;
        using var handlers = new UnhandledExceptions(Dispatcher.CurrentDispatcher, diagnostics);

        Assert.True(startup.TryOpenWindow(handlers, () => { }));
        Assert.Empty(dialog.Errors);
    }

    private byte[] UnfinishedJournal()
    {
        var path = Path.Combine(root, "donor.db");
        using var connection = StateDatabase.Open(path).Connect();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE marker (content BLOB); INSERT INTO marker VALUES (zeroblob(100));";
        command.ExecuteNonQuery();
        command.CommandText =
            "PRAGMA cache_size = 1; BEGIN; UPDATE marker SET content = zeroblob(200); "
            + "INSERT INTO marker VALUES (zeroblob(100000));";
        command.ExecuteNonQuery();
        using var journal = new FileStream(path + "-journal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[journal.Length];
        journal.ReadExactly(bytes);
        Assert.NotEmpty(bytes);
        return bytes;
    }

    private void AssertDialog(string expected)
    {
        var (title, message) = Assert.Single(dialog.Errors);
        Assert.Equal(Strings.MainWindowTitle, title);
        Assert.Equal(expected, message);
    }

    private string DiagnosticsText() =>
        string.Concat(Directory.GetFiles(locations.DefaultLogFolder, "SayWhat_Diagnostics_*").Select(File.ReadAllText));

    private void SetFolder(string field, string folder)
    {
        startup.Start();
        Directory.Delete(locations.DefaultLogFolder, recursive: true);
        if (Directory.Exists(locations.DefaultModelFolder))
        {
            Directory.Delete(locations.DefaultModelFolder, recursive: true);
        }

        var settings = JsonNode.Parse(File.ReadAllText(locations.SettingsFile))!;
        settings["general"]![field] = folder;
        File.WriteAllText(locations.SettingsFile, settings.ToJsonString());
    }

    private static void BlockWithFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty);
    }
}
