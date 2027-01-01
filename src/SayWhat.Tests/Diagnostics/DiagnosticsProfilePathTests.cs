using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;

namespace SayWhat.Tests.Diagnostics;

public sealed class DiagnosticsProfilePathTests : IDisposable
{
    private const string Variable = "%USERPROFILE%";

    private static readonly string Profile =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');

    private readonly string _dir = Directory.CreateTempSubdirectory("saywhat-profile-").FullName;
    private readonly DiagnosticsLog _log;

    public DiagnosticsProfilePathTests() => _log = new DiagnosticsLog(_dir, TimeSpan.FromDays(1));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void DownloadErrorCauseHoldsNoProfilePath()
    {
        var cause = $"opus-mt-ru-en: Access to the path '{Profile}\\AppData\\model.onnx' is denied.";

        _log.RecordError("DownloadManager", "Disk", cause);

        AssertEntry($"DownloadManager: Disk: opus-mt-ru-en: Access to the path '{Variable}\\AppData\\model.onnx' is denied.");
    }

    [Fact]
    public void ExceptionMessageHoldsNoProfilePath()
    {
        var missing = Path.Combine(Profile, "saywhat-missing-" + Guid.NewGuid().ToString("N"), "a.txt");
        var exception = Assert.ThrowsAny<IOException>(() => File.ReadAllText(missing));

        _log.RecordEngineFailure("Lite", EngineErrorCategory.Unavailable, exception.Message);

        var entry = Entry();
        Assert.Contains(Variable, entry);
        Assert.DoesNotContain(Profile, entry, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FileNameHoldsNoProfilePath()
    {
        _log.RecordError("SessionLogger", "IOException", fileName: Path.Combine(Profile, "Documents", "a.txt"));

        AssertEntry("SessionLogger: IOException, a.txt");
    }

    [Fact]
    public void UnreadableLineTextHoldsNoProfilePath()
    {
        _log.RecordUnreadableLine("Local.txt", 1, $"Speaker > see {Profile}\\a.txt");

        AssertEntry($"Unreadable line, Local.txt line 1: see {Variable}\\a.txt");
    }

    [Fact]
    public void EveryTextArgumentHoldsNoProfilePath()
    {
        _log.RecordError(Profile, Profile, Profile);
        _log.RecordEngineFailure(Profile, EngineErrorCategory.Timeout);

        var entries = Entries();
        Assert.Equal(2, entries.Length);
        Assert.EndsWith($" {Variable}: {Variable}: {Variable}", entries[0]);
        Assert.EndsWith($" Engine {Variable}: Timeout", entries[1]);
    }

    public static TheoryData<string> Spellings() =>
    [
        Profile.ToUpperInvariant(),
        Profile.ToLowerInvariant(),
        Profile.Replace('\\', '/'),
        Profile.Replace('/', '\\'),
        Profile.Replace("\\", "\\\\"),
    ];

    [Theory]
    [MemberData(nameof(Spellings))]
    public void AnySpellingOfTheProfileFolderIsReplaced(string spelling)
    {
        _log.RecordError("Downloader", "IOException", $"open {spelling}/a.txt failed");

        AssertEntry($"Downloader: IOException: open {Variable}/a.txt failed");
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("'", "'.")]
    [InlineData("", ".")]
    [InlineData("", ", then stopped")]
    [InlineData("", " is not available")]
    [InlineData("", " and D:\\data\\a.txt differ")]
    [InlineData("file:///", "")]
    public void TheBareProfileFolderIsReplaced(string before, string after)
    {
        _log.RecordError("Downloader", "IOException", $"path {before}{Profile}{after}");

        AssertEntry($"Downloader: IOException: path {before}{Variable}{after}");
    }

    [Theory]
    [InlineData("son\\a.txt")]
    [InlineData("2\\a.txt")]
    [InlineData("_old\\a.txt")]
    [InlineData("-admin\\a.txt")]
    [InlineData(".DOMAIN\\a.txt")]
    public void AnotherFolderStartingWithTheSameTextIsUnchanged(string rest)
    {
        var path = Profile + rest;

        _log.RecordError("Downloader", "IOException", path);

        AssertEntry($"Downloader: IOException: {path}");
    }

    [Theory]
    [InlineData("move ", " to \\\\nas\\share failed")]
    [InlineData("", " is read-only, see /docs")]
    [InlineData("", " Smith\\a.txt")]
    public void ASpaceEndsTheProfileFolder(string before, string after)
    {
        _log.RecordError("Downloader", "IOException", $"{before}{Profile}{after}");

        AssertEntry($"Downloader: IOException: {before}{Variable}{after}");
    }

    [Fact]
    public void PathOutsideTheProfileIsUnchanged()
    {
        const string path = @"D:\SayWhat\models\model.onnx";

        _log.RecordError("Downloader", "IOException", path);

        AssertEntry($"Downloader: IOException: {path}");
    }

    private void AssertEntry(string body) => Assert.Equal(body, Entry()[21..]);

    private string Entry() => Assert.Single(Entries());

    private string[] Entries()
    {
        _log.Flush();
        return File.ReadAllLines(_log.FilePath);
    }
}
