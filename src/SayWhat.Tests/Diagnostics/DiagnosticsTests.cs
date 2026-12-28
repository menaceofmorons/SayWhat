using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;

namespace SayWhat.Tests.Diagnostics;

public sealed class DiagnosticsTests : IDisposable
{
    private static readonly TimeSpan CleanUpAge = TimeSpan.FromDays(30);

    private readonly string _dir = Directory.CreateTempSubdirectory("saywhat-diag-").FullName;
    private readonly ManualClock _clock = new() { Now = new DateTimeOffset(2026, 12, 28, 14, 3, 5, TimeSpan.Zero) };

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private DiagnosticsLog Create(string? folder = null) => new(folder ?? _dir, CleanUpAge, _clock);

    private static string[] Entries(DiagnosticsLog log) => File.ReadAllLines(log.FilePath);

    [Fact]
    public void Launch_CreatesOneFileNamedWithUtcLaunchTime()
    {
        _clock.Now = new DateTimeOffset(2026, 12, 29, 1, 3, 5, TimeSpan.FromHours(2));

        var log = Create();
        _clock.Now = _clock.Now.AddHours(1);
        log.RecordError("Downloader", "HttpRequestException");

        Assert.Equal("SayWhat_Diagnostics_20261228_230305.txt", Path.GetFileName(log.FilePath));
        Assert.Equal([log.FilePath], Directory.GetFiles(_dir));
    }

    [Fact]
    public void Launch_CreatesMissingLogFolder()
    {
        var log = Create(Path.Combine(_dir, "missing", "logs"));

        Assert.True(File.Exists(log.FilePath));
    }

    [Fact]
    public void Entries_CarryUtcTimeAndDetails()
    {
        var log = Create();
        _clock.Now = new DateTimeOffset(2026, 12, 28, 17, 0, 9, TimeSpan.FromHours(2));

        log.RecordError("Settings", "InvalidValue", "out of range", @"C:\Users\someone\settings.json", 12);
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout, "no reply");
        log.RecordError("Updates", "HttpRequestException");

        Assert.Equal(
            [
                "2026-12-28T15:00:09Z Settings: InvalidValue, settings.json line 12: out of range",
                "2026-12-28T15:00:09Z Engine Lite: Timeout: no reply",
                "2026-12-28T15:00:09Z Updates: HttpRequestException",
            ],
            Entries(log));
    }

    [Fact]
    public void Entry_StaysOnOneLine()
    {
        var log = Create();

        log.RecordError("Downloader", "IOException", "first\r\nsecond\nthird");

        Assert.Equal(["2026-12-28T14:03:05Z Downloader: IOException: first second third"], Entries(log));
    }

    [Theory]
    [InlineData(
        "[ 2026.12.28 14:00:00 ] Some Speaker > hello > there",
        "Unreadable line, Local.txt line 7: hello > there")]
    [InlineData("Some Speaker > ", "Unreadable line, Local.txt line 7: ")]
    [InlineData("Some Speaker says hello", "Unreadable line, Local.txt line 7, length 23")]
    public void UnreadableLine_NeverRecordsTheSpeaker(string raw, string expected)
    {
        var log = Create();

        log.RecordUnreadableLine(Path.Combine(_dir, "Local.txt"), 7, raw);

        var entry = Assert.Single(Entries(log));
        Assert.Equal("2026-12-28T14:03:05Z " + expected, entry);
        Assert.DoesNotContain("Speaker", entry);
    }

    [Theory]
    [InlineData("abcdefghij0123456789", true)]
    [InlineData("sk-proj-AbC123-dEf456-GhI789", true)]
    [InlineData("abcdefghij012345678", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyz", false)]
    [InlineData("012345678901234567890123", false)]
    [InlineData("abcdefghij_0123456789", false)]
    public void KeyLikeText_IsRedactedFromEveryKindOfEntry(string text, bool redacted)
    {
        var log = Create();

        log.RecordError("Cloud", "Rejected", $"key {text} refused");
        log.RecordEngineFailure("Cloud", EngineErrorCategory.Authentication, $"key={text}.");
        log.RecordUnreadableLine("Local.txt", 1, $"Speaker > {text}");

        var entries = Entries(log);
        Assert.Equal(3, entries.Length);
        Assert.All(entries, entry =>
        {
            Assert.Equal(!redacted, entry.Contains(text));
            Assert.Equal(redacted, entry.Contains(DiagnosticsLog.Redaction));
        });
    }

    [Fact]
    public void IdenticalEngineFailures_WithinAMinute_CollapseIntoOneCountedEntry()
    {
        var log = Create();

        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout, "slow");
        log.RecordError("Downloader", "IOException");
        _clock.Now = _clock.Now.AddSeconds(30);
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout, "slow");
        _clock.Now = _clock.Now.AddSeconds(29);
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout, "slow");

        Assert.Equal(
            [
                "2026-12-28T14:03:05Z Engine Lite: Timeout: slow (count 3)",
                "2026-12-28T14:03:05Z Downloader: IOException",
            ],
            Entries(log));
    }

    [Fact]
    public void IdenticalEngineFailures_AMinuteApart_AreSeparateEntries()
    {
        var log = Create();

        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout);
        _clock.Now = _clock.Now.AddMinutes(1);
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout);
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout);

        Assert.Equal(
            [
                "2026-12-28T14:03:05Z Engine Lite: Timeout",
                "2026-12-28T14:04:05Z Engine Lite: Timeout (count 2)",
            ],
            Entries(log));
    }

    [Theory]
    [InlineData("Other", EngineErrorCategory.Timeout, "slow")]
    [InlineData("Lite", EngineErrorCategory.Unavailable, "slow")]
    [InlineData("Lite", EngineErrorCategory.Timeout, "offline")]
    public void DifferingEngineFailures_AreNotCollapsed(string engine, EngineErrorCategory category, string cause)
    {
        var log = Create();

        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout, "slow");
        log.RecordEngineFailure(engine, category, cause);

        Assert.Equal(2, Entries(log).Length);
    }

    [Fact]
    public void UnreadableLines_RaiseTheEvent_OtherEntriesDoNot()
    {
        var log = Create();
        var raised = 0;
        log.UnreadableLinesRecorded += () => raised++;

        log.RecordError("Downloader", "IOException");
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout);
        Assert.Equal(0, raised);

        log.RecordUnreadableLine("Local.txt", 1, "one");
        log.RecordUnreadableLine("Local.txt", 2, "two");
        Assert.Equal(2, raised);
    }

    [Fact]
    public void ThrowingSubscriber_DoesNotStopTheCaller()
    {
        var log = Create();
        log.UnreadableLinesRecorded += () => throw new InvalidOperationException();

        log.RecordUnreadableLine("Local.txt", 1, "one");

        Assert.Single(Entries(log));
    }

    [Fact]
    public void DeleteExpiredFiles_DeletesOnlyOldDiagnosticsFiles()
    {
        string[] expired =
        [
            "SayWhat_Diagnostics_20261128_140304.txt",
            "SayWhat_Diagnostics_20260101_000000.txt",
            "SayWhat_Diagnostics_20260101_000000.txt.tmp",
        ];
        string[] kept =
        [
            "SayWhat_Diagnostics_20261128_140305.txt",
            "SayWhat_Diagnostics_20261227_000000.txt",
            "SayWhat_Diagnostics_20260101_000000.txt.bak",
            "SayWhat_Diagnostics_notes.txt",
            "SayWhat_Local_20260101_000000.txt",
        ];
        foreach (var name in expired.Concat(kept))
        {
            File.WriteAllText(Path.Combine(_dir, name), "x");
        }

        var log = Create();
        log.DeleteExpiredFiles();

        Assert.Equal(
            kept.Append(Path.GetFileName(log.FilePath)).Order(StringComparer.Ordinal),
            Directory.GetFiles(_dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DeleteExpiredFiles_SkipsAFileItCannotDelete()
    {
        var held = Path.Combine(_dir, "SayWhat_Diagnostics_20260101_000000.txt");
        var other = Path.Combine(_dir, "SayWhat_Diagnostics_20260102_000000.txt");
        File.WriteAllText(held, "x");
        File.WriteAllText(other, "x");
        var log = Create();

        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            log.DeleteExpiredFiles();
        }

        Assert.True(File.Exists(held));
        Assert.False(File.Exists(other));
    }

    [Fact]
    public void UnusableLogFolder_NeverStopsTheCaller()
    {
        var blocker = Path.Combine(_dir, "file");
        File.WriteAllText(blocker, "x");
        var raised = 0;

        var log = Create(Path.Combine(blocker, "logs"));
        log.UnreadableLinesRecorded += () => raised++;
        log.DeleteExpiredFiles();
        log.RecordError("Downloader", "IOException");
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout);
        log.RecordEngineFailure("Lite", EngineErrorCategory.Timeout);
        log.RecordUnreadableLine("Local.txt", 1, "one");

        Assert.Equal(1, raised);
        Assert.False(File.Exists(log.FilePath));
    }

    [Fact]
    public void FailedWrite_IsRecoveredByTheNextWrite()
    {
        var log = Create();

        using (new FileStream(log.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            log.RecordError("Downloader", "first");
        }

        log.RecordError("Downloader", "second");

        Assert.Equal(2, Entries(log).Length);
        Assert.Equal([log.FilePath], Directory.GetFiles(_dir));
    }
}
