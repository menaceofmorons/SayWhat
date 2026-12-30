using System.Text;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Pipeline;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Routing;
using SayWhat.Core.Settings;
using SayWhat.Platform.Windows;
using SayWhat.Platform.Windows.LogIngest;

namespace SayWhat.Tests;

public sealed class IngestDetectionProtectionIntegrationTests : IClassFixture<FastTextModelFixture>, IDisposable
{
    private const string Rule = "---------------------------------------------------------------";
    private const string Bom = "\uFEFF";
    private const string Target = "en";
    private const string Reply = "EN: ";
    private const string Url = "https://example.com/fleet";
    private const string Unreadable = "not a chat line";
    private const string German = "Wir treffen uns heute Abend in Jita und fliegen gemeinsam zum Ziel";
    private const string Russian = "Мы встречаемся сегодня вечером в Jita и летим вместе на Рифтер к цели";
    private const string Hindi = "आज शाम को हम सब मिलकर अपने लक्ष्य की ओर चलेंगे";
    private const string Japanese = "今夜はJitaで会いましょう";
    private const string English = "Is anyone heading to the market tonight, we need more hands for the fleet";
    private const string BracketOnly = "Bitte lest heute Abend die neue Anleitung im Forum [3] bevor wir losfliegen";
    private const string BracketAndUrl = "Bitte lest heute Abend die neue Anleitung [3] bevor wir losfliegen, siehe " + Url;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<string, ClientLog> ClientLogs = new()
    {
        ["en"] = new(["Channel ID", "Channel Name", "Listener", "Session started"], ":", "Local", "Corp", "Pilot One"),
        ["de"] = new(["Kanal-ID", "Kanalname", "Zuhörer", "Sitzung gestartet"], ":", "Lokal", "Korporation", "Jörg Müller"),
        ["fr"] = new(["ID du canal", "Nom du canal", "Auditeur", "Session commencée"], " :", "Local", "Corporation", "Éloïse"),
        ["es"] = new(["ID del canal", "Nombre del canal", "Oyente", "Sesión iniciada"], ":", "Local", "Corporación", "Señor Núñez"),
        ["ru"] = new(["ID канала", "Название канала", "Слушатель", "Сеанс начат"], ":", "Локальный", "Корпорация", "Иван Петров"),
        ["ja"] = new(["チャンネルID", "チャンネル名", "リスナー", "セッション開始"], "：", "ローカル", "コーポレーション", "山田太郎"),
        ["zh"] = new(["频道ID", "频道名称", "收听者", "会话开始"], "：", "本地", "军团", "张伟"),
        ["ko"] = new(["채널 ID", "채널 이름", "청취자", "세션 시작"], ":", "지역", "기업", "김민수"),
    };

    private readonly FastTextModelFixture model;
    private readonly string root = Path.Combine(Path.GetTempPath(), "saywhat-chain-" + Guid.NewGuid().ToString("N"));
    private readonly string chatLogs;
    private readonly ReferenceDatabase reference;

    public IngestDetectionProtectionIntegrationTests(FastTextModelFixture model)
    {
        this.model = model;
        chatLogs = Path.Combine(root, "Chatlogs");
        Directory.CreateDirectory(chatLogs);

        var sde = SyntheticSde.Create();
        sde.Set(
            "types",
            false,
            SyntheticSde.ShipLine(600, 25, code => code switch { "en" => "Rifter", "ru" => "Рифтер", _ => $"Rifter-{code}" }),
            SyntheticSde.ShipLine(601, 25, code => $"Hawk-{code}"),
            SyntheticSde.ShipLine(602, 25, code => $"Vargur-{code}"));
        sde.Set(
            "mapSolarSystems",
            false,
            SolarSystem(30000001, _ => "Jita"),
            SolarSystem(30000002, code => $"Tanoo-{code}"),
            SolarSystem(30000003, code => $"Amarr-{code}"));
        var database = Path.Combine(root, "reference.db");
        new SdeImporter(sde, new SdeImportOptions { MinimumShipTypes = 3, MinimumSolarSystems = 3 }).Import(database);
        reference = new ReferenceDatabase(database);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    public static TheoryData<string, string> EncodingsAndClientLanguages()
    {
        var data = new TheoryData<string, string>();
        foreach (var encoding in new[] { "utf8", "utf8bom", "utf16le" })
        {
            foreach (var language in ClientLogs.Keys)
            {
                data.Add(encoding, language);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EncodingsAndClientLanguages))]
    public async Task SyntheticSession_RunsFromLogFolderThroughDetectionProtectionAndRestore(string encodingName, string client)
    {
        var log = ClientLogs[client];
        var encoding = EncodingFor(encodingName);
        var localPath = Path.Combine(chatLogs, $"{log.Local}_20261123_100000_111.txt");
        var corpPath = Path.Combine(chatLogs, $"{log.Corp}_20261123_100500_111.txt");
        using var local = CreateHeld(localPath, encoding, Header(log, "local_111", log.Local, "2026.11.23 10:00:00"));
        using var corp = CreateHeld(
            corpPath,
            encoding,
            Header(log, "corp_9", log.Corp, "2026.11.23 10:05:00") + Line("Other Pilot", "backlog line") + "\r\n");
        using var stale = CreateHeld(
            Path.Combine(chatLogs, $"SayWhat_20261123_100000_111.txt"),
            encoding,
            Header(log, "local_111", log.Local, "2026.11.23 10:00:00"));

        var diagnostics = new DiagnosticsLog(Path.Combine(root, "diagnostics"), TimeSpan.FromDays(1));
        using var watcher = new LogWatcher(
            new ConfiguredEveLogFolder(() => chatLogs),
            new WindowsLogLockProbe(),
            new LogWatcherOptions(PollInterval: TimeSpan.FromMilliseconds(20)),
            diagnostics);
        var pilot = Assert.Single(watcher.ListLivePilots());
        Assert.Equal(log.Pilot, pilot.Listener);
        Assert.Equal(new[] { log.Corp, log.Local }.Order(StringComparer.OrdinalIgnoreCase), pilot.Channels.Select(c => c.ChannelName));
        var channel = pilot.Channels.Single(c => c.ChannelId == "corp_9");

        var store = new SessionLineStore();
        var engine = new BracketDroppingEngine();
        var faults = new List<SessionFault>();
        var warnings = new List<ParseWarning>();
        using var ended = new ManualResetEventSlim();
        var stage = new TranslationQueue(
            store,
            new RulesEngine([new EngineSettings("Lite", EngineType.Lite, 20)]),
            new Dictionary<string, IEngine> { ["Lite"] = engine },
            SettingsDefaults.Thresholds);
        var front = new PipelineFront(
            store,
            new FastTextLanguageDetector(model.ModelPath),
            reference,
            Target,
            translationEnabled: true,
            pending => stage.Submit(pending));
        using var ingest = new SessionIngest(watcher, channel, line => front.Submit(line), warnings.Add, diagnostics);
        ingest.Faulted += faults.Add;
        front.Faulted += faults.Add;
        stage.Faulted += faults.Add;
        ingest.SessionEnded += ended.Set;

        ingest.Start();
        Assert.Equal(log.Pilot, ingest.Header!.Listener);
        Write(
            corp,
            encoding,
            Line("EVE System", "Channel changed") +
            Line(log.Pilot, German) +
            Line("Other Pilot", German) +
            Line("Other Pilot", Russian) +
            "\r\n" +
            Line("Other Pilot", Hindi) +
            Unreadable + "\r\n" +
            Line("Other Pilot", Japanese) +
            Line("Other Pilot", English) +
            Line("Other Pilot", BracketOnly) +
            Line("Other Pilot", BracketAndUrl));

        SpinWait.SpinUntil(() => store.Count >= 10 && store.Snapshot().All(line => LineStates.IsFinal(line.State)), Wait);
        local.Dispose();
        Assert.True(ended.Wait(Wait, TestContext.Current.CancellationToken), "no session end after the Local log was released");
        ingest.Dispose();
        await front.DisposeAsync();
        await stage.DisposeAsync();
        diagnostics.Flush();

        Assert.Empty(faults);
        var lines = store.Snapshot();
        Assert.Equal(
            [
                (LineState.PassThrough, null, null),
                (LineState.PassThrough, null, null),
                (LineState.Translated, "de", Reply + German),
                (LineState.Translated, "ru", Reply + Russian.Replace("Рифтер", "Rifter", StringComparison.Ordinal)),
                (LineState.Translated, "hi", Reply + Hindi),
                (LineState.PassThrough, null, null),
                (LineState.Translated, "ja", Reply + Japanese),
                (LineState.SameLanguage, "en", null),
                (LineState.Translated, "de", Reply + BracketOnly),
                (LineState.Translated, "de", Reply + BracketAndUrl),
            ],
            lines.Select(line => (line.State, line.LanguageCode, line.TranslatedText)));
        Assert.Equal(
            [German, Russian, Hindi, Japanese, BracketOnly, BracketAndUrl],
            lines.Where(line => line.State == LineState.Translated).Select(line => line.OriginalText));

        Assert.Equal(6, engine.Received.Count);
        Assert.DoesNotContain("Jita", engine.Received[0]);
        Assert.DoesNotContain("Рифтер", engine.Received[1]);
        Assert.DoesNotContain("Jita", engine.Received[3]);
        Assert.Equal(BracketOnly, engine.Received[4]);
        Assert.DoesNotContain("[3]", engine.Received[5]);
        Assert.DoesNotContain(Url, engine.Received[5]);

        var warning = Assert.Single(warnings);
        var fileLine = ReadShared(corpPath, encoding).Split("\r\n").ToList().IndexOf(Unreadable) + 1;
        Assert.Equal((ParseWarningKind.LineUnparseable, (int?)fileLine), (warning.Kind, warning.LineNumber));
        Assert.Contains(
            $"Unreadable line, {Path.GetFileName(corpPath)} line {fileLine}, length {Unreadable.Length}",
            File.ReadAllText(diagnostics.FilePath));
    }

    private static string SolarSystem(int id, Func<string, string> name) =>
        $"{{\"solarSystemID\":{id},\"name\":{SyntheticSde.NameMap(name)}}}";

    private static Encoding EncodingFor(string name) => name switch
    {
        "utf16le" => Encoding.Unicode,
        "utf8bom" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
        _ => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
    };

    private static string Header(ClientLog log, string channelId, string channelName, string start) =>
        string.Join(
            "\r\n",
            "",
            "",
            "",
            "",
            "        " + Rule,
            "",
            $"          {log.Labels[0]}{log.Colon}      {channelId}",
            $"          {log.Labels[1]}{log.Colon}    {channelName}",
            $"          {log.Labels[2]}{log.Colon}        {log.Pilot}",
            $"          {log.Labels[3]}{log.Colon} {start}",
            "        " + Rule,
            "") + "\r\n";

    private static string Line(string speaker, string text) => $"{Bom}[ 2026.11.23 10:06:00 ] {speaker} > {text}\r\n";

    private static FileStream CreateHeld(string path, Encoding encoding, string content)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(encoding.GetPreamble());
        Write(stream, encoding, content);
        return stream;
    }

    private static void Write(FileStream stream, Encoding encoding, string text)
    {
        stream.Write(encoding.GetBytes(text));
        stream.Flush();
    }

    private static string ReadShared(string path, Encoding encoding)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, encoding);
        return reader.ReadToEnd();
    }

    private sealed record ClientLog(string[] Labels, string Colon, string Local, string Corp, string Pilot);

    private sealed class BracketDroppingEngine : IEngine
    {
        public List<string> Received { get; } = [];

        public EngineDescription Describe() => new("BracketDropping", EngineLocality.Local, "characters", false, 1);

        public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation) =>
            Task.FromResult<PrepareResult>(new PrepareResult.Ready());

        public Task<TranslationResult> Translate(string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Received.Add(protectedText);
            return Task.FromResult(TranslationResult.Success(
                Reply + protectedText.Replace("[[", "[", StringComparison.Ordinal).Replace("]]", "]", StringComparison.Ordinal)));
        }

        public Task Release() => Task.CompletedTask;
    }
}
