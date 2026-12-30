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
using SayWhat.Core.Sessions;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Tests.LogIngest;

namespace SayWhat.Tests.Sessions;

[Collection(SerialTimingCollection.Name)]
public sealed class SessionManagerTests : IAsyncLifetime
{
    private const string Rule = "---------------------------------------------------------------";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-session-").FullName;
    private readonly FakeLogLockProbe probe = new();
    private readonly FakeServer server = new();
    private readonly StubEngine engine = new();
    private readonly ConcurrentQueue<string> events = new();
    private readonly ConcurrentQueue<LineChange> changes = new();
    private readonly ConcurrentQueue<TranslationState> states = new();
    private readonly ConcurrentQueue<Banner> banners = new();
    private readonly ConcurrentQueue<DownloadProgress> progress = new();
    private readonly ConcurrentQueue<StubDetector> detectors = new();
    private readonly string eveFolder;
    private readonly string logFolder;
    private readonly StateDatabase state;
    private readonly DiagnosticsLog diagnostics;
    private readonly ModelFolder models;
    private readonly DownloadManager downloads;
    private readonly ReferenceDataManager referenceData;
    private readonly SessionManager manager;
    private AppSettings settings;
    private volatile bool detectorLoads = true;

    public SessionManagerTests()
    {
        eveFolder = Directory.CreateDirectory(Path.Combine(root, "eve")).FullName;
        logFolder = Path.Combine(root, "saywhat");
        state = StateDatabase.Open(Path.Combine(root, "state.db"));
        diagnostics = new DiagnosticsLog(Path.Combine(root, "diagnostics"), TimeSpan.FromDays(30));
        models = new ModelFolder(Path.Combine(root, "models"), []);
        Directory.CreateDirectory(models.Root);
        downloads = new DownloadManager(state, diagnostics, TimeProvider.System, server, _ => long.MaxValue);
        referenceData = new ReferenceDataManager(
            models, new ModelInventory(state, models, TimeProvider.System), downloads, diagnostics, _ => true);
        settings = SettingsDefaults.FirstRun("en", eveFolder, logFolder, models.Root);
        manager = new SessionManager(new SessionServices(
            () => settings,
            probe,
            new Dictionary<string, IEngine> { [SettingsDefaults.LiteEngineName] = engine },
            referenceData,
            new ReferenceDatabase(models.ReferenceDatabasePath),
            downloads,
            () =>
            {
                var detector = new StubDetector(detectorLoads);
                detectors.Enqueue(detector);
                return detector;
            },
            diagnostics,
            "1.0.0-test",
            WatcherOptions: new LogWatcherOptions(PollInterval: TimeSpan.FromMilliseconds(20), UseFileNotifications: false)));
        manager.SessionStarted += info => events.Enqueue($"started {info.ChannelName}");
        manager.SessionEnded += info => events.Enqueue($"ended {info.ChannelName}");
        manager.LineChanged += change =>
        {
            changes.Enqueue(change);
            events.Enqueue($"line {change.Line.OriginalText}");
        };
        manager.TranslationStateChanged += states.Enqueue;
        manager.BannerRaised += banners.Enqueue;
        manager.DownloadProgressed += progress.Enqueue;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await manager.DisposeAsync();
        await referenceData.DisposeAsync();
        await downloads.DisposeAsync();
        diagnostics.Flush();
        await TemporaryDirectory.DeleteAsync(root);
    }

    [Fact]
    public void Start_HasNoPilotAndTranslationOff()
    {
        Assert.Null(manager.ActiveSession);
        Assert.False(manager.Translation.Enabled);
    }

    [Fact]
    public async Task SelectChannel_StartsASessionWithALogAndEmptyView()
    {
        var local = Channel("Local", Chat("Other", "backlog"));

        Assert.True(manager.SelectChannel(local));
        Append(local, Chat("Other", "hello"));
        await WaitFor(() => changes.Count == 1);

        var info = manager.ActiveSession!;
        Assert.Equal(("Pilot One", "Local"), (info.Pilot, info.ChannelName));
        Assert.Equal(["started Local", "line hello"], events);
        Assert.Equal(LineState.PassThroughTranslationOff, changes.Single().Line.State);
        await manager.DisposeAsync();
        var log = ReadLog(info);
        Assert.Contains("Pilot: Pilot One", log);
        Assert.Contains("Other > hello", log);
        Assert.DoesNotContain("backlog", log);
    }

    [Fact]
    public async Task SelectChannel_TheFollowedOneKeepsTheSession()
    {
        var local = Channel("Local");
        manager.SelectChannel(local);
        var info = manager.ActiveSession;

        Assert.True(manager.SelectChannel(local));

        Assert.Equal(info, manager.ActiveSession);
        await manager.DisposeAsync();
        Assert.Equal(["started Local", "ended Local"], events);
    }

    [Fact]
    public async Task SelectChannel_AnotherEndsTheFirstAndKeepsTheSwitch()
    {
        MakeReady();
        var local = Channel("Local");
        var fleet = Channel("Fleet");
        Assert.True(manager.SetTranslation(true));
        manager.SelectChannel(local);
        var first = manager.ActiveSession!;

        manager.SelectChannel(fleet);
        var second = manager.ActiveSession!;
        Append(local, Chat("Other", "old channel"));
        Append(fleet, Chat("Other", "privet"));
        await WaitFor(() => changes.Any(change => change.Line.State == LineState.Translated));

        Assert.True(manager.Translation.Enabled);
        Assert.Equal(
            ["started Local", "ended Local", "started Fleet"],
            events.Where(entry => !entry.StartsWith("line ", StringComparison.Ordinal)));
        Assert.DoesNotContain(changes, change => change.Line.OriginalText == "old channel");
        Assert.NotEqual(first.SessionLogPath, second.SessionLogPath);
        await manager.DisposeAsync();
        Assert.Contains("Channel: Local", ReadLog(first));
        Assert.Contains("Other > RU EN:privet", ReadLog(second));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SetTranslation_DoesNothingUntilNamesAndDetectorAreReady(bool reference, bool detector)
    {
        if (reference)
        {
            MakeReferenceData();
        }

        if (detector)
        {
            File.WriteAllBytes(models.DetectorPath, [1]);
        }

        ReferenceItem[] missing =
        [
            .. reference ? [] : new[] { ReferenceItem.ReferenceData },
            .. detector ? [] : new[] { ReferenceItem.Detector },
        ];

        Assert.False(manager.SetTranslation(true));
        await manager.DisposeAsync();

        Assert.False(manager.Translation.Enabled);
        Assert.Equal(missing, states.Single().Missing);
        Assert.False(states.Single().Enabled);
        Assert.Equal(BannerKind.MissingComponents, banners.Single().Kind);
        Assert.Equal(missing, banners.Single().Missing);
    }

    [Fact]
    public async Task SetTranslation_DuringASessionTranslatesAndStops()
    {
        var local = Channel("Local");
        manager.SelectChannel(local);
        MakeReady();

        Assert.True(manager.SetTranslation(true));
        Append(local, Chat("Other", "privet"));
        await WaitFor(() => changes.Any(change => change.Line.State == LineState.Translated));
        Assert.True(manager.SetTranslation(false));
        Append(local, Chat("Other", "poka"));
        await WaitFor(() => changes.Any(change => change.Line.OriginalText == "poka"));

        Assert.Equal(LineState.PassThroughTranslationOff, changes.Last().Line.State);
        Assert.Equal([true, false], states.Select(entry => entry.Enabled));
        Assert.Single(detectors);
    }

    [Fact]
    public async Task ClientClose_FailsPendingAndHeldLinesAndClosesTheLog()
    {
        MakeReady();
        await MeasureDownloadSpeed();
        engine.Download = new TaskCompletionSource<PrepareResult>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        var local = Channel("Local");
        manager.SetTranslation(true);
        manager.SelectChannel(local);
        var info = manager.ActiveSession!;
        Append(local, Chat("Other", "pervyy"));
        await WaitFor(() => changes.Count == 1);
        await WaitFor(() => engine.Prepares == 1);
        await Task.Delay(TimeSpan.FromSeconds(1), Token);
        Append(local, Chat("Other", "vtoroy"));
        await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
        Assert.Single(changes);

        probe.Set(local.LocalLogPath, LogLockState.NotHeld);
        await WaitFor(() => events.Contains("ended Local"));
        Assert.Null(manager.ActiveSession);
        await manager.DisposeAsync();

        var log = ReadLog(info);
        Assert.Contains("Other > RU ✕ pervyy", log);
        Assert.Contains("Other > RU ✕ vtoroy", log);
        Assert.DoesNotContain("…", log);
        Assert.Single(changes);
        Assert.Equal("ended Local", events.Last());
        Assert.True(manager.Translation.Enabled);
    }

    [Fact]
    public async Task UnreadableLines_FromTheWatcherAndIngestReachDiagnostics()
    {
        var local = Channel("Local");
        File.WriteAllText(Path.Combine(eveFolder, "Corp_20261124_090000_1.txt"), "no header here\r\n", Encoding.Unicode);

        manager.ListLivePilots();
        manager.SelectChannel(local);
        Append(local, "Someone > not a chat line\r\n");
        await WaitFor(() => banners.Any(banner => banner.Kind == BannerKind.UnreadableLines));
        diagnostics.Flush();

        var written = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains("LogWatcher: HeaderUnreadable, Corp_20261124_090000_1.txt", written);
        Assert.Contains("Unreadable line, Local_20261124_090000_1.txt", written);
    }

    [Fact]
    public async Task SelectChannel_AnUnreadableLogEndsTheSessionAtOnce()
    {
        var local = Channel("Local");
        File.Delete(local.FilePath);

        Assert.False(manager.SelectChannel(local));
        Assert.Null(manager.ActiveSession);
        await manager.DisposeAsync();

        Assert.Equal(["started Local", "ended Local"], events);
        Assert.Single(Directory.GetFiles(logFolder, "SayWhat_Local_*.txt"));
        Assert.Contains(banners, banner => banner.Kind == BannerKind.UnreadableLines);
    }

    [Fact]
    public async Task DownloadProgressAndReadinessArriveAsEvents()
    {
        MakeReferenceData();

        referenceData.Start();
        await WaitFor(() => states.Any(entry => entry.Missing.Count == 0));

        Assert.False(states.Last().Enabled);
        await WaitFor(() => progress.Any(entry => entry.ItemId == ModelItem.DetectorId));
    }

    [Fact]
    public async Task SelectChannel_AnUnreadableReferenceDatabaseStartsNoSession()
    {
        File.WriteAllText(models.ReferenceDatabasePath, "not a database, only text long enough to be read as a header");
        var local = Channel("Local");

        Assert.False(manager.SelectChannel(local));

        Assert.Null(manager.ActiveSession);
        File.Delete(models.ReferenceDatabasePath);
        MakeReferenceData();
        Assert.True(manager.SelectChannel(local));
        await manager.DisposeAsync();
        diagnostics.Flush();
        Assert.Equal(["started Local", "ended Local"], events);
        Assert.Contains("SessionManager: SqliteException: session start", File.ReadAllText(diagnostics.FilePath));
        Assert.Equal(2, engine.Releases);
        Assert.Equal(2, Directory.GetFiles(logFolder, "SayWhat_Local_*").Length);
    }

    [Fact]
    public async Task SetTranslation_ADetectorThatDoesNotLoadLeavesTheSwitchOff()
    {
        MakeReady();
        manager.SelectChannel(Channel("Local"));
        detectorLoads = false;

        Assert.False(manager.SetTranslation(true));

        Assert.False(manager.Translation.Enabled);
        Assert.True(detectors.Single().Disposed);
        detectorLoads = true;
        Assert.True(manager.SetTranslation(true));
        Assert.Equal(2, detectors.Count);
        await manager.DisposeAsync();
        Assert.Equal([ReferenceItem.Detector], Assert.Single(banners).Missing);
        AssertDetectorFailureRecorded();
    }

    [Fact]
    public async Task SelectChannel_ADetectorThatDoesNotLoadIsReportedAndKeepsTheSwitch()
    {
        MakeReady();
        Assert.True(manager.SetTranslation(true));
        detectorLoads = false;

        Assert.True(manager.SelectChannel(Channel("Local")));

        Assert.True(manager.Translation.Enabled);
        await manager.DisposeAsync();
        Assert.True(detectors.Single().Disposed);
        Assert.Equal(BannerKind.MissingComponents, Assert.Single(banners).Kind);
        Assert.Equal([ReferenceItem.Detector], banners.Single().Missing);
        Assert.True(states.Last().Enabled);
        Assert.Equal([ReferenceItem.Detector], states.Last().Missing);
        AssertDetectorFailureRecorded();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadinessChangeTriesTheDetectorAgain(bool loads)
    {
        MakeReady();
        Assert.True(manager.SetTranslation(true));
        detectorLoads = false;
        var local = Channel("Local");
        manager.SelectChannel(local);
        detectorLoads = loads;
        File.Delete(models.DetectorPath);

        referenceData.Start();
        await WaitFor(() => detectors.Count == 2);
        Assert.NotNull(manager.ActiveSession);

        if (loads)
        {
            Append(local, Chat("Other", "privet"));
            await WaitFor(() => changes.Any(change => change.Line.State == LineState.Translated));
        }

        await manager.DisposeAsync();
        Assert.Equal(loads ? 1 : 2, banners.Count);
    }

    private void AssertDetectorFailureRecorded()
    {
        diagnostics.Flush();
        Assert.Contains("SessionManager: NotReady: language detector", File.ReadAllText(diagnostics.FilePath));
    }

    [Fact]
    public async Task SelectChannel_ATargetThatIsNotAClientLanguageUsesTheShipNameLanguageSetting()
    {
        settings = settings with { General = settings.General with { TargetLanguage = "nl", ShipNameLanguage = "ja" } };
        MakeReady();
        var local = Channel("Local");
        Assert.True(manager.SetTranslation(true));
        manager.SelectChannel(local);

        Append(local, Chat("Other", "привет Ship0-ru"));
        await WaitFor(() => changes.Any(change => change.Line.State == LineState.Translated));

        Assert.Equal("EN:привет Ship0-ja", changes.Last().Line.TranslatedText);
    }

    private static string Chat(string speaker, string text) => $"[ 2026.11.24 10:00:00 ] {speaker} > {text}\r\n";

    private static async Task WaitFor(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(Patience);
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), limit.Token);
        }
    }

    private static void Append(LiveChannel channel, string text)
    {
        using var stream = new FileStream(channel.FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(Encoding.Unicode.GetBytes(text));
    }

    private static string ReadLog(SessionInfo info) => File.ReadAllText(info.SessionLogPath);

    private LiveChannel Channel(string name, params string[] backlog)
    {
        var id = name.ToLowerInvariant();
        var header = string.Join(
            "\r\n",
            Rule,
            $"  Channel ID:      {id}",
            $"  Channel Name:    {name}",
            "  Listener:        Pilot One",
            "  Session started: 2026.11.24 09:00:00",
            Rule) + "\r\n";
        var path = Path.Combine(eveFolder, $"{name}_20261124_090000_1.txt");
        File.WriteAllText(path, header + string.Concat(backlog), Encoding.Unicode);
        var localPath = Path.Combine(eveFolder, "Local_20261124_090000_1.txt");
        probe.Set(localPath, LogLockState.Held);
        return new LiveChannel("Pilot One", id, name, path, localPath, null);
    }

    private void MakeReferenceData() =>
        new SdeImporter(SyntheticSde.Create(), new SdeImportOptions { MinimumShipTypes = 3, MinimumSolarSystems = 3 })
            .Import(models.ReferenceDatabasePath, Token);

    private void MakeReady()
    {
        MakeReferenceData();
        File.WriteAllBytes(models.DetectorPath, [1]);
    }

    private async Task MeasureDownloadSpeed()
    {
        var result = await downloads.DownloadAsync(
            new DownloadRequest(
                "speed",
                [new DownloadFile(new Uri("https://dl.fbaipublicfiles.com/speed"), Path.Combine(root, "speed"))],
                _ => Task.FromResult(true)),
            Token);
        Assert.True(result.Succeeded, $"{result.Failure}: {result.Detail}");
        Assert.NotNull(downloads.BytesPerSecond);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1_000_000]) });
    }

    private sealed class StubDetector(bool loads) : ILanguageDetector, IDisposable
    {
        public bool IsReady => loads;

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;

        public DetectionResult Detect(string text) => new("ru", 1, TextScript.Latin);
    }

    private sealed class StubEngine : IEngine
    {
        private int prepares;
        private int releases;

        public Task<PrepareResult>? Download { get; set; }

        public int Prepares => Volatile.Read(ref prepares);

        public int Releases => Volatile.Read(ref releases);

        public EngineDescription Describe() => new("Stub", EngineLocality.Local, "characters", false, 1);

        public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Interlocked.Increment(ref prepares);
            return Task.FromResult<PrepareResult>(
                Download is { } download ? new PrepareResult.NeedsDownload(1000, download) : new PrepareResult.Ready());
        }

        public Task<TranslationResult> Translate(
            string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation) =>
            Task.FromResult(TranslationResult.Success("EN:" + protectedText));

        public Task Release()
        {
            Interlocked.Increment(ref releases);
            return Task.CompletedTask;
        }
    }
}
