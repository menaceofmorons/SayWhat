using Microsoft.Data.Sqlite;
using SayWhat.Core.Models;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;

namespace SayWhat.Tests;

public sealed class ModelInventoryTests : IDisposable
{
    private static readonly string[] RequiredFiles = ["vocab.json", "onnx/encoder.onnx"];
    private static readonly LanguagePair Russian = new("ru", "en");

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-inventory-").FullName;
    private readonly ModelFolder folder;
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero));

    public ModelInventoryTests()
    {
        folder = new ModelFolder(Path.Combine(root, "models"), RequiredFiles);
        Directory.CreateDirectory(folder.Root);
    }

    private static DateOnly FirstDay => new(2026, 3, 14);

    private string DatabasePath => Path.Combine(root, "state.db");

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Upgrade_FromVersionOneAddsBothTablesOnceAndKeepsTheirContent()
    {
        var old = StateDatabase.Open(DatabasePath, [StateUpgrades.Steps[0]]);
        Assert.Equal(0L, Scalar(old, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'"));

        var upgraded = StateDatabase.Open(DatabasePath);
        Scalar(upgraded, "INSERT INTO model_item VALUES ('detector', 'Detector', NULL, NULL, 5, '2026-01-02', 'lid.176.ftz')");
        Scalar(upgraded, "INSERT INTO download_state VALUES ('detector', 'https://example.test/lid', 3, 5, NULL, 'tag')");
        var reopened = StateDatabase.Open(DatabasePath);

        Assert.Equal((long)StateUpgrades.Steps.Count, Scalar(reopened, "PRAGMA user_version"));
        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM model_item"));
        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM download_state"));
    }

    [Fact]
    public void Add_RecordsSizeTodayAndFileNameOfEachItem()
    {
        WriteFile("lid.176.ftz", 7);
        WriteFile("reference.db", 11);
        WritePair("ru-en", 3);
        var inventory = Inventory();

        inventory.AddDetector();
        inventory.AddReferenceData();
        inventory.AddLitePair(Russian);

        Assert.Equal(
            [
                new ModelItem("detector", ModelItemKind.Detector, null, 7, FirstDay, "lid.176.ftz"),
                new ModelItem("lite/ru-en", ModelItemKind.LitePair, Russian, 6, FirstDay, "lite/ru-en"),
                new ModelItem("reference-data", ModelItemKind.ReferenceData, null, 11, FirstDay, "reference.db"),
            ],
            inventory.Items());
    }

    [Fact]
    public void Add_ReplacesTheRecordOfTheSameItem()
    {
        WriteFile("reference.db", 11);
        var inventory = Inventory();
        inventory.AddReferenceData();

        WriteFile("reference.db", 20);
        clock.Advance(TimeSpan.FromDays(2));
        inventory.AddReferenceData();

        var item = Assert.Single(inventory.Items());
        Assert.Equal(20, item.SizeBytes);
        Assert.Equal(FirstDay.AddDays(2), item.LastUsed);
    }

    [Fact]
    public void Add_RefusesAnItemThatIsNotOnDisk()
    {
        WriteFile("lite/ru-en/vocab.json", 3);
        var inventory = Inventory();

        Assert.Throws<FileNotFoundException>(() => inventory.AddDetector());
        Assert.Throws<FileNotFoundException>(() => inventory.AddReferenceData());
        Assert.Throws<FileNotFoundException>(() => inventory.AddLitePair(Russian));
        Assert.Empty(inventory.Items());
    }

    [Fact]
    public void MarkUsed_SetsTodayOnThatItemOnly()
    {
        WriteFile("lid.176.ftz", 7);
        WritePair("ru-en", 3);
        var inventory = Inventory();
        inventory.AddDetector();
        inventory.AddLitePair(Russian);
        clock.Advance(TimeSpan.FromDays(5));

        Assert.True(inventory.MarkUsed("lite/ru-en"));
        Assert.False(inventory.MarkUsed("lite/de-en"));

        Assert.Equal(FirstDay.AddDays(5), inventory.Find("lite/ru-en")!.LastUsed);
        Assert.Equal(FirstDay, inventory.Find(ModelItem.DetectorId)!.LastUsed);
    }

    [Fact]
    public void Remove_DeletesTheRecordAndLeavesTheFile()
    {
        WriteFile("lid.176.ftz", 7);
        var inventory = Inventory();
        inventory.AddDetector();

        Assert.True(inventory.Remove(ModelItem.DetectorId));
        Assert.False(inventory.Remove(ModelItem.DetectorId));

        Assert.Null(inventory.Find(ModelItem.DetectorId));
        Assert.True(File.Exists(folder.DetectorPath));
    }

    [Theory]
    [InlineData("lid.176.ftz", "detector", ModelItemKind.Detector)]
    [InlineData("reference.db", "reference-data", ModelItemKind.ReferenceData)]
    public void Reconcile_AdoptsAnUnrecordedSingleFileItem(string file, string id, ModelItemKind kind)
    {
        WriteFile(file, 9);
        var inventory = Inventory();

        inventory.Reconcile();

        Assert.Equal(new ModelItem(id, kind, null, 9, FirstDay, file), Assert.Single(inventory.Items()));
    }

    [Fact]
    public void Reconcile_AdoptsAnUnrecordedCompleteLitePair()
    {
        WritePair("ru-en", 4);
        var inventory = Inventory();

        inventory.Reconcile();

        Assert.Equal(
            new ModelItem("lite/ru-en", ModelItemKind.LitePair, Russian, 8, FirstDay, "lite/ru-en"),
            Assert.Single(inventory.Items()));
    }

    [Fact]
    public void Reconcile_IgnoresPartialAndUnknownFiles()
    {
        WriteFile("lid.176.ftz.partial", 1);
        WriteFile("reference.db.partial", 1);
        WriteFile("user-model.gguf", 1);
        WriteFile("lite/de-en/vocab.json", 1);
        WriteFile("lite/de-en/onnx/encoder.onnx.partial", 1);
        WritePair("notes", 1);
        WritePair("fr-en.old", 1);
        WritePair("es-en-copy", 1);
        var inventory = Inventory();

        inventory.Reconcile();

        Assert.Empty(inventory.Items());
    }

    [Fact]
    public void Reconcile_RemovesRecordsWhoseFilesAreGoneAndKeepsTheRest()
    {
        WriteFile("lid.176.ftz", 7);
        WriteFile("reference.db", 11);
        WritePair("ru-en", 3);
        var inventory = Inventory();
        inventory.Reconcile();
        clock.Advance(TimeSpan.FromDays(3));

        File.Delete(folder.DetectorPath);
        File.Delete(Path.Combine(folder.PathFor(Russian), "vocab.json"));
        inventory.Reconcile();

        var kept = Assert.Single(inventory.Items());
        Assert.Equal(ModelItem.ReferenceDataId, kept.Id);
        Assert.Equal(FirstDay, kept.LastUsed);
    }

    [Fact]
    public void Reconcile_WithoutAModelFolderRemovesEveryRecord()
    {
        WritePair("ru-en", 3);
        var inventory = Inventory();
        inventory.Reconcile();

        Directory.Delete(folder.Root, recursive: true);
        inventory.Reconcile();

        Assert.Empty(inventory.Items());
    }

    [Fact]
    public void FromSettings_CreatesTheConfiguredFolderWhenAbsent()
    {
        var configured = Path.Combine(root, "chosen", "models");
        var settings = SettingsDefaults.FirstRun("en", root, root, configured).General;

        var opened = ModelFolder.FromSettings(settings, RequiredFiles);

        Assert.True(Directory.Exists(configured));
        Assert.Equal(Path.Combine(configured, "lid.176.ftz"), opened.DetectorPath);
        Assert.Equal(Path.Combine(configured, "reference.db"), opened.ReferenceDatabasePath);
        Assert.Equal(Path.Combine(configured, "lite", "ru-en"), opened.PathFor(Russian));
    }

    private static long Scalar(StateDatabase database, string sql)
    {
        using var connection = database.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
    }

    private ModelInventory Inventory() => new(StateDatabase.Open(DatabasePath), folder, clock);

    private void WritePair(string name, int bytesPerFile)
    {
        foreach (var file in RequiredFiles)
        {
            WriteFile($"lite/{name}/{file}", bytesPerFile);
        }
    }

    private void WriteFile(string relativePath, int length)
    {
        var path = Path.Combine(folder.Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
