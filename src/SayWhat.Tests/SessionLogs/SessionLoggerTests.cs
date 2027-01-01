using System.Diagnostics;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.SessionLogs;
using SayWhat.Tests.Lines;

namespace SayWhat.Tests.SessionLogs;

public sealed class SessionLoggerTests : IAsyncLifetime
{
    private const string Time = "[12:00:00]";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "saywhat-log-" + Guid.NewGuid().ToString("N"));
    private readonly SessionLineStore _store = new();
    private readonly FixedClock _clock = new(new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero));

    private string LogFolder => Path.Combine(_root, "logs");

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await TemporaryDirectory.DeleteAsync(_root);

    [Fact]
    public async Task FileNameAndHeaderFollowTheEveFileAndTheClock()
    {
        await using var logger = Create(Never);
        await logger.CloseAsync();

        Assert.Equal(Path.Combine(LogFolder, "SayWhat_Fleet_Ops_20260304_050607_12345.txt"), logger.FilePath);
        Assert.Equal(
            [
                "SayWhat session log",
                "Channel: Fleet Ops",
                "Pilot: Test Pilot",
                "Session start: 2026.03.04 05:06:07 UTC",
                "SayWhat version: 1.2.3",
                "Target language: en",
                string.Empty,
            ],
            File.ReadAllLines(logger.FilePath));
    }

    [Fact]
    public async Task AnExistingLogIsNeverOverwritten()
    {
        await using var first = Create(Never);
        await first.CloseAsync();
        await using var second = Create(Never);
        await second.CloseAsync();

        Assert.EndsWith("SayWhat_Fleet_Ops_20260304_050608_12345.txt", second.FilePath);
        Assert.Equal(2, Directory.GetFiles(LogFolder).Length);
    }

    [Fact]
    public void AFileNameThatIsNotAnEveLogIsRefused() =>
        Assert.Throws<ArgumentException>(() => SessionLogLayout.FileName("notes.txt", _clock.GetUtcNow()));

    [Theory]
    [InlineData(LineState.PassThrough, "[12:00:00] Pilot > original")]
    [InlineData(LineState.PassThroughTranslationOff, "[12:00:00] Pilot > original")]
    [InlineData(LineState.SameLanguage, "[12:00:00] Pilot > original")]
    [InlineData(LineState.LanguageUnknown, "[12:00:00] Pilot > ? original")]
    [InlineData(LineState.Pending, "[12:00:00] Pilot > RU … original")]
    [InlineData(LineState.Translated, "[12:00:00] Pilot > RU hello")]
    [InlineData(LineState.Failed, "[12:00:00] Pilot > RU ✕ original")]
    public void EveryLineStateHasTheViewLayout(LineState state, string expected)
    {
        var line = LineTestData.Make(1, state) with { TranslatedText = state == LineState.Translated ? "hello" : null };

        Assert.Equal(expected, SessionLogLayout.Format(line));
    }

    [Fact]
    public void LinesWithoutSpeakerOrTimeAndWithBreaksStayOnOneLine()
    {
        var line = LineTestData.Make(1, LineState.PassThrough) with
        {
            TimestampText = null,
            Speaker = null,
            OriginalText = "one\r\ntwo",
        };

        Assert.Equal("one two", SessionLogLayout.Format(line));
    }

    [Fact]
    public async Task LinesAreAppendedAtOnce()
    {
        await using var logger = Create(Never);

        _store.Add(LineTestData.Make(1));
        _store.Add(LineTestData.Make(2, LineState.SameLanguage));

        await Until(() => Body(logger).Length == 2);
        Assert.Equal([$"{Time} Pilot > RU … original", $"{Time} Pilot > original"], Body(logger));
    }

    [Fact]
    public async Task ABurstOfBackFillsCausesOneRewrite()
    {
        await using var logger = Create(TimeSpan.FromSeconds(2));
        for (var sequence = 1; sequence <= 5; sequence++)
        {
            _store.Add(LineTestData.Make(sequence));
        }

        await Until(() => Body(logger).Length == 5);
        for (var sequence = 1; sequence <= 5; sequence++)
        {
            Translate(sequence, "hello");
        }

        await Until(() => logger.Rewrites == 1);
        await Until(() => Body(logger).All(line => line == $"{Time} Pilot > RU hello"));
        await logger.CloseAsync();
        Assert.Equal(1, logger.Rewrites);
    }

    [Fact]
    public async Task NewLinesAreAppendedWhileARewriteWaits()
    {
        await using var logger = Create(Never);
        _store.Add(LineTestData.Make(1));
        await Until(() => Body(logger).Length == 1);
        Translate(1, "hello");
        _store.Add(LineTestData.Make(2));

        await Until(() => Body(logger).Length == 2);
        Assert.Equal($"{Time} Pilot > RU … original", Body(logger)[0]);
        Assert.Equal(0, logger.Rewrites);
    }

    [Fact]
    public async Task RewritesAreInEveTimestampOrderWithTiesAndUntimedLinesKeptInPlace()
    {
        await using var logger = Create(Never);
        _store.Add(Timed(1, "12:00:05", "late"));
        _store.Add(Timed(2, "12:00:01", "early"));
        _store.Add(Timed(3, "12:00:01", "tie"));
        _store.Add(LineTestData.Make(4, LineState.PassThrough) with
        {
            TimestampText = null,
            TimestampUtc = null,
            Speaker = null,
            OriginalText = "untimed",
        });

        await logger.CloseAsync();

        Assert.Equal(
            ["[12:00:01] Pilot > early", "[12:00:01] Pilot > tie", "untimed", "[12:00:05] Pilot > late"],
            Body(logger));
    }

    [Fact]
    public async Task AnInterruptedRewriteKeepsThePreviousFileAndALaterOneRecovers()
    {
        var diagnostics = Diagnostics();
        await using var logger = Create(Short, diagnostics);
        _store.Add(LineTestData.Make(1));
        await Until(() => Body(logger).Length == 1);
        var previous = File.ReadAllText(logger.FilePath);

        using (new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            Translate(1, "hello");
            await Until(() => Recorded(diagnostics) && !File.Exists(logger.FilePath + ".tmp"));
            Assert.Equal(previous, File.ReadAllText(logger.FilePath));
            Assert.False(File.Exists(logger.FilePath + ".tmp"));
        }

        _store.Add(LineTestData.Make(2));

        await Until(() => logger.Rewrites == 1);
        Assert.True(Body(logger) is [var first, _] && first == $"{Time} Pilot > RU hello");
    }

    [Fact]
    public async Task AFailedAppendRewritesTheWholeLogAtTheNextLine()
    {
        var diagnostics = Diagnostics();
        await using var logger = Create(Never, diagnostics);
        _store.Add(LineTestData.Make(1));
        await Until(() => Body(logger).Length == 1);

        using (new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            _store.Add(LineTestData.Make(2));
            await Until(() => Recorded(diagnostics));
        }

        _store.Add(LineTestData.Make(3));

        await Until(() => logger.Rewrites == 1);
        Assert.Equal(3, Body(logger).Length);
    }

    [Fact]
    public async Task AnUnusableFolderNeverStopsTheSessionAndRecoversLater()
    {
        var diagnostics = Diagnostics();
        Directory.CreateDirectory(_root);
        File.WriteAllText(LogFolder, "in the way");
        await using var logger = Create(Never, diagnostics);
        await Until(() => Recorded(diagnostics));

        File.Delete(LogFolder);
        _store.Add(LineTestData.Make(1));

        await Until(() => File.Exists(logger.FilePath) && Body(logger).Length == 1);
    }

    [Fact]
    public async Task CloseWritesEveryLineWithNoPendingMarkerAndIgnoresLaterChanges()
    {
        await using var logger = Create(Never);
        _store.Add(LineTestData.Make(1));
        _store.Add(LineTestData.Make(2));
        Translate(1, "hello");

        await logger.CloseAsync();
        _store.Add(LineTestData.Make(3));
        await _store.FlushAsync(TestContext.Current.CancellationToken);

        Assert.Equal([$"{Time} Pilot > RU hello", $"{Time} Pilot > RU ✕ original"], Body(logger));
        Assert.Equal([logger.FilePath], Directory.GetFiles(LogFolder));
    }

    [Fact]
    public async Task TheClosingWriteIsRetriedUntilABriefLockIsReleased()
    {
        await using var logger = Create(Never);
        _store.Add(LineTestData.Make(1));
        await Until(() => Body(logger).Length == 1);

        using var reader = new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        _clock.TimerCreated = due =>
        {
            if (due == SessionLogger.CloseRetryDelay)
            {
                reader.Dispose();
            }
        };
        await logger.CloseAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);

        Assert.Equal([$"{Time} Pilot > RU ✕ original"], Body(logger));
        Assert.Equal([logger.FilePath], Directory.GetFiles(LogFolder));
    }

    [Fact]
    public async Task ClosingGivesUpAfterTheRetriesWhenTheLockIsNeverReleased()
    {
        var diagnostics = Diagnostics();
        await using var logger = Create(Never, diagnostics);
        _store.Add(LineTestData.Make(1));
        await Until(() => Body(logger).Length == 1);
        var previous = File.ReadAllText(logger.FilePath);
        var retries = 0;
        _clock.TimerCreated = due => retries += due == SessionLogger.CloseRetryDelay ? 1 : 0;

        using (new FileStream(logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await logger.CloseAsync().WaitAsync(Wait, TestContext.Current.CancellationToken);
        }

        Assert.Equal(SessionLogger.CloseRetries, retries);
        Assert.True(Recorded(diagnostics));
        Assert.Equal(previous, File.ReadAllText(logger.FilePath));
        Assert.Equal([logger.FilePath], Directory.GetFiles(LogFolder));
    }

    private static Line Timed(int sequence, string time, string text) =>
        LineTestData.Make(sequence, LineState.PassThrough) with
        {
            TimestampText = "2026.01.01 " + time,
            TimestampUtc = DateTimeOffset.Parse("2026-01-01T" + time + "Z", System.Globalization.CultureInfo.InvariantCulture),
            OriginalText = text,
        };

    private static string[] Body(SessionLogger logger)
    {
        if (!File.Exists(logger.FilePath))
        {
            return [];
        }

        try
        {
            using var stream = new FileStream(
                logger.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            return lines.Skip(6).ToArray();
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static bool Recorded(DiagnosticsLog diagnostics)
    {
        diagnostics.Flush();
        return File.Exists(diagnostics.FilePath)
            && File.ReadAllText(diagnostics.FilePath).Contains(SessionLogger.Component, StringComparison.Ordinal);
    }

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Wait, "condition not reached");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private DiagnosticsLog Diagnostics() => new(Path.Combine(_root, "diagnostics"), TimeSpan.FromDays(30));

    private SessionLogger Create(TimeSpan interval, DiagnosticsLog? diagnostics = null) =>
        new(
            _store,
            new SessionLogInfo(
                LogFolder,
                Path.Combine("chat", "Fleet_Ops_20260101_110000_12345.txt"),
                "Fleet Ops",
                "Test Pilot",
                "1.2.3",
                "en"),
            diagnostics,
            _clock,
            interval);

    private void Translate(int sequence, string text) =>
        _store.Update(
            LineTestData.Make(sequence).LineId,
            line => line with { State = LineState.Translated, TranslatedText = text });

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public Action<TimeSpan>? TimerCreated { get; set; }

        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerCreated?.Invoke(dueTime);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
