using System.Collections.Concurrent;
using System.Net;
using System.Text;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.SessionLogs;
using SayWhat.Core.Sessions;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Engines.Lite;
using SayWhat.Tests.LogIngest;
using static SayWhat.Tests.LiteTestSupport;

namespace SayWhat.Tests;

[Collection(SerialTimingCollection.Name)]
public sealed partial class SessionIntegrationTests : IAsyncDisposable
{
    private const string Rule = "---------------------------------------------------------------";
    private const string Listener = "Pilot One";
    private const int ModelFileSize = 64;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LogReadInterval = TimeSpan.FromSeconds(2);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-session-integration-").FullName;
    private readonly FakeLogLockProbe probe = new();
    private readonly GatedPublisher publisher = new();
    private readonly ConcurrentQueue<string> timeline = new();
    private readonly ConcurrentQueue<LineChange> changes = new();
    private readonly ConcurrentQueue<DownloadProgress> progress = new();
    private readonly object viewing = new();
    private readonly List<LineId> viewOrder = [];
    private readonly Dictionary<LineId, Line> viewLines = [];
    private readonly string eveFolder;
    private readonly string logFolder;
    private readonly DiagnosticsLog diagnostics;
    private ModelServices? models;
    private SessionManager? manager;
    private int second;

    public SessionIntegrationTests()
    {
        eveFolder = Directory.CreateDirectory(Path.Combine(root, "eve")).FullName;
        logFolder = Path.Combine(root, "saywhat");
        diagnostics = new DiagnosticsLog(Path.Combine(root, "diagnostics"), TimeSpan.FromDays(30));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SessionManager Manager => manager!;

    private Line[] View
    {
        get
        {
            lock (viewing)
            {
                return viewOrder.Select(id => viewLines[id]).ToArray();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        publisher.OpenAll();
        if (manager is not null)
        {
            await manager.DisposeAsync();
        }

        if (models is not null)
        {
            await models.DisposeAsync();
        }

        diagnostics.Flush();
        await TemporaryDirectory.DeleteAsync(root);
    }

    [Fact]
    public async Task A_session_runs_from_start_to_close_through_the_core_commands_and_events()
    {
        var engine = new StandInEngine();
        Compose(_ => engine);
        Assert.Null(Manager.ActiveSession);
        Assert.False(Manager.Translation.Enabled);
        var files = WriteChannels("Local", "Fleet");

        var pilot = Assert.Single(Manager.ListLivePilots());
        Assert.Equal(["Fleet", "Local"], pilot.Channels.Select(channel => channel.ChannelName));
        var local = pilot.Channels.Single(channel => channel.ChannelName == "Local");
        Assert.True(Manager.SelectChannel(local));
        var info = Manager.ActiveSession!;

        Say(files["Local"], "Other", "privet before the switch");
        await WaitFor(() => View.Length == 1);
        Assert.True(Manager.SetTranslation(true));
        Say(files["Local"], Listener, "мой ответ");
        Say(files["Local"], "EVE System", "Channel changed to Local : Sys1");
        Say(files["Local"], "Other", "hello there");
        Say(files["Local"], "Other", "qq zzz");
        Say(files["Local"], "Other", "привет Ship1-ru в Sys2 http://example.com/a 42");
        await WaitFor(() => View.Length == 6 && View[5].State == LineState.Translated);

        Assert.Equal(
            [
                LineState.PassThroughTranslationOff,
                LineState.PassThrough,
                LineState.PassThrough,
                LineState.SameLanguage,
                LineState.LanguageUnknown,
                LineState.Translated,
            ],
            View.Select(line => line.State));
        var request = Assert.Single(engine.Requests);
        Assert.DoesNotContain("Ship1", request);
        Assert.DoesNotContain("Sys2", request);
        Assert.DoesNotContain("http", request);
        Assert.Equal("EN:привет Ship1 в Sys2 http://example.com/a 42", View[5].TranslatedText);
        await WaitForLog(info, View.Select(SessionLogLayout.Format));

        var shown = View.Select(SessionLogLayout.Format).ToArray();
        probe.Set(local.LocalLogPath, LogLockState.NotHeld);
        await WaitFor(() => timeline.Contains("ended Local"));
        Assert.Null(Manager.ActiveSession);
        Assert.True(Manager.Translation.Enabled);
        await Manager.DisposeAsync();

        Assert.Equal(shown, LogBody(info));
        Assert.Equal("[10:00:05] Other > ? qq zzz", shown[4]);
        Assert.Equal("[10:00:06] Other > RU EN:привет Ship1 в Sys2 http://example.com/a 42", shown[5]);
        var header = File.ReadAllLines(info.SessionLogPath).Take(6).ToArray();
        Assert.Equal(["SayWhat session log", "Channel: Local", $"Pilot: {Listener}"], header.Take(3));
        Assert.Equal(["SayWhat version: 1.0.0-test", "Target language: en"], header.Skip(4));
        Assert.Equal("started Local", timeline.First());
        Assert.Equal("ended Local", timeline.Last());
        Assert.Contains("translation True", timeline);
    }

    [Fact]
    public async Task Back_fills_in_any_order_keep_arrival_order_and_rewrite_the_log_while_the_session_runs()
    {
        var engine = new StandInEngine(parallel: 3) { Holds = _ => true };
        var file = StartLocal(_ => engine);
        var info = Manager.ActiveSession!;
        string[] texts = ["первый", "второй", "третий"];
        foreach (var text in texts)
        {
            Say(file, "Other", text);
        }

        await WaitFor(() => View.Length == 3 && engine.Requests.Count == 3);
        await WaitForLog(
            info,
            ["[10:00:01] Other > RU … первый", "[10:00:02] Other > RU … второй", "[10:00:03] Other > RU … третий"]);

        foreach (var (text, translated) in texts.Reverse().Zip([1, 2, 3]))
        {
            engine.Answer(text);
            await WaitFor(() => View.Count(line => line.State == LineState.Translated) == translated);
        }

        Assert.Equal(texts, View.Select(line => line.OriginalText));
        Assert.Equal(
            texts.Reverse(),
            changes.Where(change => change.Kind == LineChangeKind.Updated).Select(change => change.Line.OriginalText));
        await WaitForLog(
            info,
            ["[10:00:01] Other > RU EN:первый", "[10:00:02] Other > RU EN:второй", "[10:00:03] Other > RU EN:третий"]);
        Assert.NotNull(Manager.ActiveSession);
        Assert.Equal([info.SessionLogPath], Directory.GetFiles(logFolder));
    }

    [Fact]
    public async Task Maximum_wait_and_queue_length_fail_lines_and_a_late_result_is_discarded()
    {
        var engine = new StandInEngine { Holds = text => text != "четвёртый" };
        var file = StartLocal(_ => engine, SettingsDefaults.Thresholds with { MaximumWaitSeconds = 3, QueueLength = 1 });
        var info = Manager.ActiveSession!;

        Say(file, "Other", "первый");
        await WaitFor(() => engine.Requests.Count == 1);
        Say(file, "Other", "второй");
        Say(file, "Other", "третий");
        await WaitFor(() => View.Length == 3 && View[1].State == LineState.Failed);

        Assert.Equal([LineState.Pending, LineState.Failed, LineState.Pending], View.Select(line => line.State));
        await WaitFor(() => View.All(line => line.State == LineState.Failed));

        engine.Answer("первый");
        Say(file, "Other", "четвёртый");
        await WaitFor(() => View.Length == 4 && View[3].State == LineState.Translated);

        Assert.Equal(["первый", "четвёртый"], engine.Requests);
        Assert.Equal(LineState.Failed, View[0].State);
        Assert.Null(View[0].TranslatedText);
        await WaitForLog(
            info,
            [
                "[10:00:01] Other > RU ✕ первый",
                "[10:00:02] Other > RU ✕ второй",
                "[10:00:03] Other > RU ✕ третий",
                "[10:00:04] Other > RU EN:четвёртый",
            ]);
        diagnostics.Flush();
        Assert.Contains("maximum wait passed", File.ReadAllText(diagnostics.FilePath));
    }

    [Fact]
    public async Task A_short_Lite_download_holds_new_lines_and_an_unestimated_one_does_not()
    {
        var germanToEnglish = publisher.Close("de-en");
        var russianToEnglish = publisher.Close("ru-en");
        var file = StartLocal(services => services.CreateLiteEngine(
            SettingsDefaults.Thresholds,
            new EngineSettings(
                SettingsDefaults.LiteEngineName, EngineType.Lite, SettingsDefaults.LocalRequestTimeoutSeconds),
            path => new TaggingTranslator(Path.GetFileName(path))));
        var info = Manager.ActiveSession!;

        Say(file, "Other", "schöne Grüße");
        await germanToEnglish.Requested.WaitAsync(Patience, Token);
        Say(file, Listener, "not held");
        await WaitFor(() => View.Length == 2);
        Assert.Equal(LineState.Pending, View[0].State);
        germanToEnglish.Open();
        await WaitFor(() => View[0].State == LineState.Translated);

        Say(file, "Other", "привет");
        await russianToEnglish.Requested.WaitAsync(Patience, Token);
        await WaitFor(() => View.Length == 3);
        await Task.Delay(Settle, Token);
        Say(file, Listener, "held own");
        Say(file, "Other", "пока");
        await Task.Delay(Settle, Token);
        Assert.Equal(3, View.Length);
        russianToEnglish.Open();
        await WaitFor(() => View.Length == 5 && View[4].State == LineState.Translated);

        Assert.Equal(["schöne Grüße", "not held", "привет", "held own", "пока"], View.Select(line => line.OriginalText));
        Assert.Equal("привет|ru-en", View[2].TranslatedText);
        Assert.Contains(progress, entry => entry.ItemId == ModelItem.LitePairId(new("ru", "en")));
        await WaitForLog(
            info,
            [
                "[10:00:01] Other > DE schöne Grüße|de-en",
                $"[10:00:02] {Listener} > not held",
                "[10:00:03] Other > RU привет|ru-en",
                $"[10:00:04] {Listener} > held own",
                "[10:00:05] Other > RU пока|ru-en",
            ]);
    }

    [Fact]
    public async Task Switching_channel_and_quitting_fail_unfinished_lines_and_close_each_log()
    {
        var engine = new StandInEngine { Holds = _ => true };
        Compose(_ => engine);
        var files = WriteChannels("Local", "Fleet");
        var channels = Manager.ListLivePilots().Single().Channels.ToDictionary(channel => channel.ChannelName);
        Assert.True(Manager.SetTranslation(true));
        Assert.True(Manager.SelectChannel(channels["Local"]));
        var first = Manager.ActiveSession!;
        Say(files["Local"], "Other", "первый");
        await WaitFor(() => engine.Requests.Count == 1);

        Assert.True(Manager.SelectChannel(channels["Fleet"]));
        var next = Manager.ActiveSession!;
        Assert.Empty(View);
        Say(files["Fleet"], "Other", "второй");
        await WaitFor(() => View.Length == 1);
        await Manager.DisposeAsync();
        engine.Answer("первый");
        engine.Answer("второй");

        Assert.Equal(["[10:00:01] Other > RU ✕ первый"], LogBody(first));
        Assert.Equal(["[10:00:02] Other > RU ✕ второй"], LogBody(next));
        Assert.Equal(
            ["translation True", "started Local", "line первый", "ended Local", "started Fleet", "line второй", "ended Fleet"],
            timeline);
        Assert.Empty(Directory.GetFiles(logFolder, "*.tmp"));
    }

    [Fact]
    public async Task Names_imported_during_a_session_are_used_without_a_restart()
    {
        var engine = new StandInEngine();
        var file = StartLocal(_ => engine);

        Say(file, "Other", "привет Ship4-ru");
        await WaitFor(() => View.Length == 1 && View[0].State == LineState.Translated);
        ImportNames(ships: 6);
        Say(file, "Other", "снова Ship4-ru");
        await WaitFor(() => View.Length == 2 && View[1].State == LineState.Translated);

        Assert.Equal(["привет Ship4-ru", "снова [[0]]"], engine.Requests);
        Assert.Equal("EN:снова Ship4", View[1].TranslatedText);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(Patience);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), limit.Token);
        }
    }

    // WORKAROUND: Windows fails File.Move(overwrite) with "Access to the path is denied" while a reader holds the target.
    private static async Task WaitForLog(SessionInfo info, IEnumerable<string> expected)
    {
        var lines = expected.ToArray();
        var waited = TimeSpan.Zero;
        do
        {
            await Task.Delay(LogReadInterval, Token);
            waited += LogReadInterval;
        }
        while (!LogBody(info).SequenceEqual(lines) && waited < Patience);

        Assert.Equal(lines, LogBody(info));
    }

    private static string[] LogBody(SessionInfo info) =>
        File.ReadAllLines(info.SessionLogPath).SkipWhile(line => line.Length > 0).Skip(1).ToArray();

    private void Compose(
        Func<ModelServices, IEngine> engine,
        ThresholdSettings? thresholds = null,
        Func<ModelServices, ILanguageDetector>? detector = null)
    {
        var state = StateDatabase.Open(Path.Combine(root, "state.db"));
        var folder = new ModelFolder(Path.Combine(root, "models"), LiteEngine.RequiredFiles);
        Directory.CreateDirectory(folder.Root);
        models = new ModelServices(
            folder,
            state,
            diagnostics,
            new DownloadManager(state, diagnostics, TimeProvider.System, publisher, _ => long.MaxValue),
            new XenovaModelCatalogue(new HttpClient(publisher)),
            _ => true);
        ImportNames(ships: 3);
        File.WriteAllBytes(folder.DetectorPath, [1]);
        models.Start();
        var settings = SettingsDefaults.FirstRun("en", eveFolder, logFolder, folder.Root) with
        {
            Thresholds = thresholds ?? SettingsDefaults.Thresholds,
        };
        Manage(settings, engine(models), () => detector?.Invoke(models) ?? new StandInDetector());
    }

    private void Manage(AppSettings settings, IEngine engine, Func<ILanguageDetector> createDetector)
    {
        var services = models!;
        manager = new SessionManager(new SessionServices(
            () => settings,
            probe,
            new Dictionary<string, IEngine> { [SettingsDefaults.LiteEngineName] = engine },
            services.ReferenceData,
            new ReferenceDatabase(services.Folder.ReferenceDatabasePath),
            services.Downloads,
            createDetector,
            diagnostics,
            "1.0.0-test",
            WatcherOptions: new LogWatcherOptions(PollInterval: TimeSpan.FromMilliseconds(20), UseFileNotifications: false)));
        manager.SessionStarted += info =>
        {
            ClearView();
            timeline.Enqueue($"started {info.ChannelName}");
        };
        manager.SessionEnded += info =>
        {
            ClearView();
            timeline.Enqueue($"ended {info.ChannelName}");
        };
        manager.LineChanged += Show;
        manager.TranslationStateChanged += state => timeline.Enqueue($"translation {state.Enabled}");
        manager.DownloadProgressed += progress.Enqueue;
    }

    private string StartLocal(Func<ModelServices, IEngine> engine, ThresholdSettings? thresholds = null)
    {
        Compose(engine, thresholds);
        var files = WriteChannels("Local");
        Assert.True(Manager.SetTranslation(true));
        Assert.True(Manager.SelectChannel(Manager.ListLivePilots().Single().Channels.Single()));
        return files["Local"];
    }

    private void Show(LineChange change)
    {
        lock (viewing)
        {
            if (change.Kind == LineChangeKind.Added)
            {
                viewOrder.Add(change.Line.LineId);
                timeline.Enqueue($"line {change.Line.OriginalText}");
            }

            viewLines[change.Line.LineId] = change.Line;
        }

        changes.Enqueue(change);
    }

    private void ClearView()
    {
        lock (viewing)
        {
            viewOrder.Clear();
            viewLines.Clear();
        }
    }

    private Dictionary<string, string> WriteChannels(params string[] names)
    {
        var files = new Dictionary<string, string>();
        foreach (var name in names)
        {
            var header = string.Join(
                "\r\n",
                Rule,
                $"  Channel ID:      {name.ToLowerInvariant()}",
                $"  Channel Name:    {name}",
                $"  Listener:        {Listener}",
                "  Session started: 2026.11.24 09:00:00",
                Rule) + "\r\n";
            files[name] = Path.Combine(eveFolder, $"{name}_20261124_090000_1.txt");
            File.WriteAllText(files[name], header, Encoding.Unicode);
        }

        probe.Set(files["Local"], LogLockState.Held);
        return files;
    }

    private void Say(string file, string speaker, string text)
    {
        var line = $"[ 2026.11.24 10:00:{++second:00} ] {speaker} > {text}\r\n";
        using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(Encoding.Unicode.GetBytes(line));
    }

    private void ImportNames(int ships) =>
        new SdeImporter(SyntheticSde.Create(ships), new SdeImportOptions { MinimumShipTypes = 3, MinimumSolarSystems = 3 })
            .Import(models!.Folder.ReferenceDatabasePath, Token);

    private sealed class StandInDetector : ILanguageDetector
    {
        public bool IsReady => true;

        public DetectionResult Detect(string text)
        {
            if (text.Contains("qq", StringComparison.Ordinal))
            {
                return new("de", 0.2, TextScript.Latin);
            }

            if (text.Any(character => character is >= 'Ѐ' and <= 'ӿ'))
            {
                return new("ru", 0.99, TextScript.Latin);
            }

            return new(text.Contains('ö') ? "de" : "en", 0.99, TextScript.Latin);
        }
    }

    private sealed class StandInEngine(int parallel = 1) : IEngine
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> answers = new();

        public ConcurrentQueue<string> Requests { get; } = new();

        public Func<string, bool> Holds { get; init; } = _ => false;

        public void Answer(string text) => Held(text).TrySetResult();

        public EngineDescription Describe() => new("Stand-in", EngineLocality.Local, "characters", false, parallel);

        public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation) =>
            Task.FromResult<PrepareResult>(new PrepareResult.Ready());

        public async Task<TranslationResult> Translate(
            string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Requests.Enqueue(protectedText);
            if (Holds(protectedText))
            {
                await Held(protectedText).Task;
            }

            return TranslationResult.Success("EN:" + protectedText);
        }

        public Task Release() => Task.CompletedTask;

        private TaskCompletionSource Held(string text) =>
            answers.GetOrAdd(text, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    private sealed class TaggingTranslator(string pair) : ILitePairTranslator
    {
        public string Translate(string text) => $"{text}|{pair}";

        public void Dispose()
        {
        }
    }

    private sealed class Gate
    {
        private readonly TaskCompletionSource requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Requested => requested.Task;

        public void Open() => opened.TrySetResult();

        public Task Pass(CancellationToken cancellation)
        {
            requested.TrySetResult();
            return opened.Task.WaitAsync(cancellation);
        }
    }

    private sealed class GatedPublisher : HttpMessageHandler
    {
        private static readonly string[] Published = ["de-en", "ru-en"];

        private readonly ConcurrentDictionary<string, Gate> gates = new();

        public Gate Close(string pair) => gates[pair] = new Gate();

        public void OpenAll()
        {
            foreach (var gate in gates.Values)
            {
                gate.Open();
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var pair = Published.FirstOrDefault(name => url.Contains($"opus-mt-{name}", StringComparison.Ordinal));
            if (pair is null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) };
            }

            if (url.Contains("/api/models/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ListingJson(ModelFileSize)) };
            }

            if (gates.TryGetValue(pair, out var gate))
            {
                await gate.Pass(cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', ModelFileSize)) };
        }
    }
}
