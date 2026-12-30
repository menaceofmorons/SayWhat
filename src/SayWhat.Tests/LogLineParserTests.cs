using System.Text;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.LogIngest;
using SayWhat.Tests.LogIngest;

namespace SayWhat.Tests;

public sealed class LogLineParserTests : IDisposable
{
    private const string Rule = "---------------------------------------------------------------";

    private static readonly string[] EnglishHeader =
    [
        Rule,
        "  Channel ID:      local_123",
        "  Channel Name:    Local",
        "  Listener:        Pilot One",
        "  Session started: 2026.11.23 10:00:00",
        Rule,
    ];

    private static readonly string[] ForeignHeader =
    [
        Rule,
        "  Kanal-ID:        local_9",
        "  Kanalname:       Lokal",
        "  Zuhörer:         Pilot One",
        "  Sitzung gestartet: 2026.11.23 10:00:00",
        Rule,
    ];

    private const string LogName = "Local_20261123_100000_111.txt";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private readonly string dir = Directory.CreateTempSubdirectory("saywhat-parser-").FullName;

    public void Dispose() => Directory.Delete(dir, recursive: true);

    private static List<DecodedLine> Decode(IEnumerable<string> lines) =>
        lines.Select((t, i) => new DecodedLine(t, i * 100L)).ToList();

    private static ParseResult Run(IEnumerable<string> lines, LogLineParser? parser = null) =>
        (parser ?? new LogLineParser()).Parse(Decode(lines));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Header_IsReadByPosition(bool english)
    {
        var parser = new LogLineParser();

        parser.Parse(Decode(english ? EnglishHeader : ForeignHeader));

        Assert.NotNull(parser.Header);
        Assert.Equal(english ? "local_123" : "local_9", parser.Header.ChannelId);
        Assert.Equal(english ? "Local" : "Lokal", parser.Header.ChannelName);
        Assert.Equal("Pilot One", parser.Header.Listener);
        Assert.Equal("2026.11.23 10:00:00", parser.Header.SessionStartText);
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero), parser.Header.SessionStartUtc);
    }

    [Fact]
    public void HeaderOnlyLog_YieldsNoLinesAndNoWarning()
    {
        var result = Run(["\uFEFF" + EnglishHeader[0], .. EnglishHeader[1..]]);

        Assert.Empty(result.Lines);
        Assert.Empty(result.Warnings);
    }

    [Theory]
    [InlineData("[ 2026.11.23 10:00:01 ] Other Pilot > hello")]
    [InlineData("[2026.11.23 10:00:01] Other Pilot > hello")]
    [InlineData("[  2026.11.23   10:00:01  ]   Other Pilot   >   hello")]
    [InlineData("\uFEFF[ 2026.11.23 10:00:01 ] Other Pilot > hello")]
    public void SpacingVariants_ParseToSameFields(string raw)
    {
        var line = Assert.Single(Run([.. EnglishHeader, raw]).Lines);

        Assert.Equal("Other Pilot", line.Speaker);
        Assert.Equal(LineKind.OtherPilot, line.Kind);
        Assert.Equal("hello", line.Text.Trim());
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 10, 0, 1, TimeSpan.Zero), line.TimestampUtc);
    }

    [Fact]
    public void TimestampText_IsPreservedAsWritten()
    {
        var line = Assert.Single(Run([.. EnglishHeader, "[ 2026.11.23 10:00:01 ] A > b"]).Lines);

        Assert.Equal("2026.11.23 10:00:01", line.TimestampText);
    }

    [Fact]
    public void Classification_UsesListenerSystemSendersAndOthers()
    {
        var parser = new LogLineParser(["EVE System", "EVE-System"]);
        var result = Run(
            [
                .. EnglishHeader,
                "[ 2026.11.23 10:00:01 ] Pilot One > mine",
                "[ 2026.11.23 10:00:02 ] EVE System > Channel MOTD",
                "[ 2026.11.23 10:00:03 ] EVE-System > Kanalwechsel",
                "[ 2026.11.23 10:00:04 ] Someone Else > hi",
            ],
            parser);

        Assert.Equal(
            [LineKind.OwnLine, LineKind.SystemMessage, LineKind.SystemMessage, LineKind.OtherPilot],
            result.Lines.Select(l => l.Kind));
    }

    [Fact]
    public void UnlistedSystemSender_IsOtherPilot()
    {
        var line = Assert.Single(Run([.. EnglishHeader, "[ 2026.11.23 10:00:01 ] EVE-System > x"]).Lines);

        Assert.Equal(LineKind.OtherPilot, line.Kind);
    }

    [Fact]
    public void SystemChange_IsEmittedForKnownSolarSystemOnly()
    {
        var parser = new LogLineParser(null, new HashSet<string> { "Jita", "Amarr" });
        var result = Run(
            [
                .. EnglishHeader,
                "[ 2026.11.23 10:00:01 ] EVE System > Channel changed to Local : Jita",
                "[ 2026.11.23 10:00:02 ] EVE System > Channel changed to Local : Nowhere",
                "[ 2026.11.23 10:00:03 ] Other > Local : Amarr",
                "[ 2026.11.23 10:00:04 ] EVE System > Jita is busy",
            ],
            parser);

        var change = Assert.Single(result.SystemChanges);
        Assert.Equal("Jita", change.SolarSystem);
        Assert.Equal(result.Lines[0].LineId, change.LineId);
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 10, 0, 1, TimeSpan.Zero), change.TimestampUtc);
    }

    [Fact]
    public void LineWithoutLeadingTimestamp_PassesThroughWithWarning()
    {
        var result = Run([.. EnglishHeader, "continuation text", "[ not a stamp ] A > b", "[ 2026.11.23 10:00:01 ] no marker"]);

        Assert.All(result.Lines, l => Assert.Equal(LineKind.Unparseable, l.Kind));
        Assert.Equal(["continuation text", "[ not a stamp ] A > b", "[ 2026.11.23 10:00:01 ] no marker"], result.Lines.Select(l => l.Text));
        Assert.Equal(3, result.Warnings.Count);
        Assert.All(result.Warnings, w => Assert.Equal(ParseWarningKind.LineUnparseable, w.Kind));
        Assert.Equal(result.Lines.Select(l => (LineId?)l.LineId), result.Warnings.Select(w => w.LineId));
    }

    [Theory]
    [InlineData("no header at all")]
    [InlineData("---------------")]
    public void UnreadableHeader_WarnsOnceAndLinesPassThrough(string firstLine)
    {
        var lines = firstLine.StartsWith('-')
            ? new[] { firstLine, "  only: one", firstLine }
            : [firstLine];

        var result = Run([.. lines, "[ 2026.11.23 10:00:01 ] A > b"]);

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(ParseWarningKind.HeaderUnreadable, warning.Kind);
        Assert.Null(warning.LineId);
        Assert.Equal("[ 2026.11.23 10:00:01 ] A > b", Assert.Single(result.Lines, l => l.Text.StartsWith('[')).Text);
    }

    [Fact]
    public void UnclosedHeader_WarnsOnceAndLaterLinesPassThrough()
    {
        var chat = Enumerable.Range(0, 20).Select(i => $"[ 2026.11.23 10:00:{i:00} ] A > b{i}").ToList();
        var parser = new LogLineParser();

        var result = Run([.. EnglishHeader[..5], .. chat], parser);

        Assert.Null(parser.Header);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal(ParseWarningKind.HeaderUnreadable, warning.Kind);
        Assert.NotEmpty(result.Lines);
        Assert.Equal(chat[^1], result.Lines[^1].Text);
    }

    [Fact]
    public void NonAsciiSpeakerAndText_AreKept()
    {
        var parser = new LogLineParser();
        var line = Assert.Single(Run([.. ForeignHeader, "[ 2026.11.23 10:00:01 ] Jörg Ünal > Привет 你好"], parser).Lines);

        Assert.Equal("Jörg Ünal", line.Speaker);
        Assert.Equal("Привет 你好", line.Text);
    }

    [Fact]
    public void LineIds_AreUniqueAndIncreasingAcrossCalls()
    {
        var parser = new LogLineParser();
        parser.Parse(Decode(EnglishHeader));
        var first = parser.Parse([new DecodedLine("[ 2026.11.23 10:00:01 ] A > 1", 500), new DecodedLine("junk", 540)]);
        var second = parser.Parse([new DecodedLine("[ 2026.11.23 10:00:02 ] A > 2", 600)]);

        var ids = first.Lines.Concat(second.Lines).Select(l => l.LineId).ToList();

        Assert.Equal([1, 2, 3], ids.Select(i => i.Sequence));
        Assert.Equal([500L, 540L, 600L], ids.Select(i => i.ByteOffset));
    }

    [Fact]
    public void ParsedLine_CarriesExactlyTheContractFields()
    {
        var names = typeof(ParsedLine).GetProperties().Select(p => p.Name).Order().ToList();

        Assert.Equal(["Kind", "LineId", "Speaker", "Text", "TimestampText", "TimestampUtc"], names);
    }

    public static TheoryData<string, string> EncodingsAndLanguages()
    {
        var data = new TheoryData<string, string>();
        foreach (var encoding in new[] { "utf8", "utf8bom", "utf16le" })
        {
            foreach (var language in ClientLanguages.Keys)
            {
                data.Add(encoding, language);
            }
        }

        return data;
    }

    private static readonly Dictionary<string, (string[] Labels, string Colon, string Channel, string Pilot, string Text)> ClientLanguages = new()
    {
        ["en"] = (["Channel ID", "Channel Name", "Listener", "Session started"], ":", "Local", "Pilot One", "hello there"),
        ["de"] = (["Kanal-ID", "Kanalname", "Zuhörer", "Sitzung gestartet"], ":", "Lokal", "Jörg Müller", "Grüße aus Jita"),
        ["fr"] = (["ID du canal", "Nom du canal", "Auditeur", "Session commencée"], " :", "Local", "Éloïse", "ça va très bien"),
        ["es"] = (["ID del canal", "Nombre del canal", "Oyente", "Sesión iniciada"], ":", "Local", "Señor Núñez", "¿qué tal?"),
        ["ru"] = (["ID канала", "Название канала", "Слушатель", "Сеанс начат"], ":", "Локальный", "Иван Петров", "всем привет"),
        ["ja"] = (["チャンネルID", "チャンネル名", "リスナー", "セッション開始"], "：", "ローカル", "山田太郎", "こんにちは"),
        ["zh"] = (["频道ID", "频道名称", "收听者", "会话开始"], "：", "本地", "张伟", "大家好"),
        ["ko"] = (["채널 ID", "채널 이름", "청취자", "세션 시작"], ":", "지역", "김민수", "안녕하세요"),
    };

    private static byte[] Encode(string text, string encodingName) => encodingName switch
    {
        "utf16le" => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)],
        "utf8bom" => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)],
        _ => Encoding.UTF8.GetBytes(text),
    };

    [Theory]
    [MemberData(nameof(EncodingsAndLanguages))]
    public void SyntheticLog_InEveryEncodingAndClientLanguage_ParsesWithoutWarning(string encodingName, string language)
    {
        var (labels, colon, channel, pilot, text) = ClientLanguages[language];
        string[] log =
        [
            "", "", "", "",
            "        " + Rule,
            "",
            $"          {labels[0]}{colon}      local_111",
            $"          {labels[1]}{colon}    {channel}",
            $"          {labels[2]}{colon}        {pilot}",
            $"          {labels[3]}{colon} 2026.11.23 10:00:00",
            "        " + Rule,
            "",
            $"\uFEFF[ 2026.11.23 10:00:01 ] EVE System > {text}",
            $"\uFEFF[ 2026.11.23 10:00:02 ] {pilot} > {text}",
            $"\uFEFF[ 2026.11.23 10:00:03 ] Other {pilot} > {text}",
        ];
        var bytes = Encode(string.Join("\r\n", log) + "\r\n", encodingName);
        var encoding = LogTextDecoder.DetectEncoding(bytes);
        var parser = new LogLineParser(fileName: LogName);

        var result = parser.Parse(LogTextDecoder.ReadCompleteLines(bytes, encoding.PreambleLength, encoding).Lines);

        Assert.Empty(result.Warnings);
        Assert.Equal(
            new LogHeader("local_111", channel, pilot, "2026.11.23 10:00:00", new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero)),
            parser.Header);
        Assert.Equal([LineKind.SystemMessage, LineKind.OwnLine, LineKind.OtherPilot], result.Lines.Select(l => l.Kind));
        Assert.All(result.Lines, l => Assert.Equal(text, l.Text));
    }

    [Theory]
    [InlineData("\uFEFF[ not a stamp ] A > b", "[ not a stamp ] A > b")]
    [InlineData("continuation text", "continuation text")]
    public void Warning_CarriesFileNameLineNumberAndRawText(string raw, string expectedRaw)
    {
        var parser = new LogLineParser(fileName: LogName);
        parser.Parse(Decode(EnglishHeader));

        var result = parser.Parse(Decode(["", raw]));

        var warning = Assert.Single(result.Warnings);
        Assert.Equal(LogName, warning.FileName);
        Assert.Equal(EnglishHeader.Length + 2, warning.LineNumber);
        Assert.Equal(expectedRaw, warning.RawText);
    }

    [Fact]
    public void ResumeAt_NumbersTheNextLineAsGiven()
    {
        var parser = new LogLineParser(fileName: LogName);
        parser.Parse(Decode(EnglishHeader));
        parser.ResumeAt(120);

        var result = parser.Parse(Decode(["junk", "junk"]));

        Assert.Equal([120, 121], result.Warnings.Select(w => w.LineNumber!.Value));
    }

    [Fact]
    public void UnreadableHeaderWarning_CarriesFileNameAndLineNumber()
    {
        var result = Run(["no header at all"], new LogLineParser(fileName: LogName));

        var warning = Assert.Single(result.Warnings);
        Assert.Equal((LogName, 1, "no header at all"), (warning.FileName, warning.LineNumber!.Value, warning.RawText));
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16le")]
    public void UnparseableLines_AreRecordedWithoutSpeakerNamesOrParsedText(string encodingName)
    {
        var path = WriteLog(encodingName, EnglishHeader, "[ 2026.11.23 10:00:01 ] Backlog Speaker > backlog words", "");
        var diagnostics = Diagnostics();
        var warnings = new List<ParseWarning>();
        var lines = new List<ParsedLine>();
        var raised = 0;
        diagnostics.UnreadableLinesRecorded += () => Interlocked.Increment(ref raised);
        using var watcher = Watcher(diagnostics);
        using var ingest = new SessionIngest(watcher, Channel(path), lines.Add, warnings.Add, diagnostics);
        ingest.Start();

        const string noMarker = "Hidden Speaker without marker";
        string[] tail =
        [
            "[ 2026.11.23 10:00:02 ] Parsed Speaker > parsed words",
            "",
            "\uFEFF[ not a stamp ] Broken Speaker > broken words",
            noMarker,
        ];
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            var encoding = encodingName == "utf16le" ? Encoding.Unicode : new UTF8Encoding(false);
            stream.Write(encoding.GetBytes(string.Join("\r\n", tail) + "\r\n"));
        }

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref raised) == 2, Wait), "lines were not recorded");
        ingest.Dispose();

        var firstTailed = EnglishHeader.Length + 3;
        var recorded = Recorded(diagnostics);
        Assert.Equal(2, recorded.Length);
        Assert.EndsWith($"Unreadable line, {LogName} line {firstTailed + 2}: broken words", recorded[0]);
        Assert.EndsWith($"Unreadable line, {LogName} line {firstTailed + 3}, length {noMarker.Length}", recorded[1]);
        var file = File.ReadAllText(diagnostics.FilePath);
        Assert.All(["Speaker", "parsed words", "backlog words", "Pilot One"], secret => Assert.DoesNotContain(secret, file));
        Assert.Equal(3, lines.Count);
        Assert.Equal(2, warnings.Count);
    }

    [Fact]
    public void UnreadableHeaderAtSessionStart_IsWarnedAndRecordedByFileName()
    {
        var path = WriteLog("utf8", ["Secret Speaker > secret words"]);
        var diagnostics = Diagnostics();
        var warnings = new List<ParseWarning>();
        using var watcher = Watcher(diagnostics);
        using var ingest = new SessionIngest(watcher, Channel(path), _ => { }, warnings.Add, diagnostics);

        ingest.Start();

        Assert.Equal(ParseWarningKind.HeaderUnreadable, Assert.Single(warnings).Kind);
        Assert.EndsWith($"SessionIngest: HeaderUnreadable, {LogName} line 1", Assert.Single(Recorded(diagnostics)));
    }

    [Fact]
    public void FileThatCannotBeOpenedAtSessionStart_IsWarnedAndRecordedByFileName()
    {
        var path = WriteLog("utf8", EnglishHeader);
        var diagnostics = Diagnostics();
        var warnings = new List<ParseWarning>();
        using var watcher = Watcher(diagnostics);
        using var ingest = new SessionIngest(watcher, Channel(path), _ => { }, warnings.Add, diagnostics);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        ingest.Start();

        var warning = Assert.Single(warnings);
        Assert.Equal((ParseWarningKind.HeaderUnreadable, LogName), (warning.Kind, warning.FileName));
        Assert.EndsWith($"SessionIngest: IOException, {LogName}", Assert.Single(Recorded(diagnostics)));
    }

    [Fact]
    public void Listing_RecordsAFileThatCannotBeOpened()
    {
        var path = WriteLog("utf8", EnglishHeader);
        var diagnostics = Diagnostics();
        using var watcher = Watcher(diagnostics);
        using var held = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        watcher.ListLivePilots();

        Assert.EndsWith($"LogWatcher: IOException, {LogName}", Assert.Single(Recorded(diagnostics)));
    }

    [Theory]
    [InlineData("Secret Speaker > secret words", 1)]
    [InlineData("", 0)]
    public void Listing_RecordsAnUnreadableHeaderByFileNameOnly(string content, int entries)
    {
        WriteLog("utf8", [content]);
        var diagnostics = Diagnostics();
        using var watcher = Watcher(diagnostics);

        watcher.ListLivePilots();

        var recorded = Recorded(diagnostics);
        Assert.Equal(entries, recorded.Length);
        Assert.All(recorded, entry => Assert.EndsWith($"LogWatcher: HeaderUnreadable, {LogName}", entry));
    }

    private string WriteLog(string encodingName, string[] lines, params string[] more)
    {
        var path = Path.Combine(dir, LogName);
        File.WriteAllBytes(path, Encode(string.Join("\r\n", [.. lines, .. more]) + "\r\n", encodingName));
        return path;
    }

    private DiagnosticsLog Diagnostics() => new(Path.Combine(dir, "diagnostics"), TimeSpan.FromDays(1));

    private LogWatcher Watcher(DiagnosticsLog diagnostics) =>
        new(
            new FakeEveLogFolder(dir),
            new FakeLogLockProbe(),
            new LogWatcherOptions(PollInterval: TimeSpan.FromMilliseconds(20), UseFileNotifications: false),
            diagnostics);

    private static LiveChannel Channel(string path) => new("Pilot One", "local", "Local", path, path, null);

    private static string[] Recorded(DiagnosticsLog diagnostics)
    {
        diagnostics.Flush();
        return File.ReadAllLines(diagnostics.FilePath);
    }
}
