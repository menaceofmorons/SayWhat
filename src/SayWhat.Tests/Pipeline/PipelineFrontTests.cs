using System.Collections.Concurrent;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Pipeline;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Routing;
using SayWhat.Core.Settings;

namespace SayWhat.Tests.Pipeline;

public sealed class PipelineFrontTests : IDisposable
{
    private const string Russian = "Привет";

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "saywhat-front-" + Guid.NewGuid().ToString("N"));
    private readonly ReferenceDatabase database;
    private readonly SessionLineStore store = new();
    private readonly List<PendingTranslation> handedOff = [];
    private readonly StubDetector detector = new();

    public PipelineFrontTests()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "reference.db");
        new SdeImporter(SyntheticSde.Create(), new SdeImportOptions { MinimumShipTypes = 3, MinimumSolarSystems = 3 }).Import(path);
        database = new ReferenceDatabase(path);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private static ParsedLine Parsed(int sequence, string text, LineKind kind = LineKind.OtherPilot) =>
        new(new LineId(sequence, sequence * 100L), "2026.01.01 12:00:00", Now, "Pilot", kind, text);

    private PipelineFront Front(bool translationEnabled = true, ReferenceDatabase? reference = null)
    {
        return new PipelineFront(store, detector, reference ?? database, "en", translationEnabled, handedOff.Add, new FixedClock());
    }

    private async Task<Line> RunOne(ParsedLine parsed, bool translationEnabled = true)
    {
        var front = Front(translationEnabled);
        front.Submit(parsed);
        await front.DisposeAsync();
        Assert.True(store.TryGet(parsed.LineId, out var line));
        return line;
    }

    private static readonly TimeSpan ShortEstimate = TimeSpan.FromSeconds(4);

    private sealed class Download : IAsyncDisposable
    {
        private readonly ConcurrentQueue<PendingTranslation> submitted = new();
        private int reported;

        public Download(SessionLineStore store, StubDetector detector, ReferenceDatabase database, TimeSpan? estimate)
        {
            detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
            Engine = new DownloadingEngine(Completion.Task);
            var lite = new EngineSettings("Lite", EngineType.Lite, 20);
            Queue = new TranslationQueue(
                store,
                new RulesEngine([lite]),
                new Dictionary<string, IEngine> { [lite.Name] = Engine },
                SettingsDefaults.Thresholds);
            Front = new PipelineFront(
                store,
                detector,
                database,
                "en",
                true,
                pending =>
                {
                    Queue.Submit(pending);
                    submitted.Enqueue(pending);
                },
                Clock,
                estimateDownload: _ => estimate);
            Queue.DownloadStarted += download =>
            {
                Front.Hold(download);
                Interlocked.Increment(ref reported);
            };
        }

        public TaskCompletionSource<PrepareResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DownloadingEngine Engine { get; }

        public HoldClock Clock { get; } = new();

        public TranslationQueue Queue { get; }

        public PipelineFront Front { get; }

        public async Task StartWith(ParsedLine first)
        {
            Front.Submit(first);
            await WaitUntil(() => Volatile.Read(ref reported) == 1);
        }

        public async Task SubmitAndProcess(params ParsedLine[] lines)
        {
            var expected = submitted.Count + lines.Count(line => line.Kind == LineKind.OtherPilot);
            foreach (var line in lines)
            {
                Front.Submit(line);
            }

            await WaitUntil(() => submitted.Count >= expected);
        }

        public async ValueTask DisposeAsync()
        {
            await Front.DisposeAsync();
            await Queue.DisposeAsync();
        }
    }

    private Download Downloading(TimeSpan? estimate) => new(store, detector, database, estimate);

    private IEnumerable<int> Sequences() => store.Snapshot().Select(line => line.LineId.Sequence);

    private IEnumerable<LineState> States() => store.Snapshot().Select(line => line.State);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ShortDownloadHoldsNewLinesAndReleasesThemInArrivalOrderOnceTranslated()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));

        await run.SubmitAndProcess(Parsed(2, "mine", LineKind.OwnLine), Parsed(3, Russian));

        Assert.Equal([1], Sequences());
        run.Completion.SetResult(new PrepareResult.Ready());
        await WaitUntil(() => store.Count == 3);

        Assert.Equal([1, 2, 3], Sequences());
        await WaitUntil(() => store.Snapshot()[0].State == LineState.Translated);
        Assert.Equal([LineState.Translated, LineState.PassThrough, LineState.Translated], States());
    }

    [Fact]
    public async Task DownloadEndingWithOnlyUntranslatedKindsHeldReleasesThem()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));
        run.Front.Submit(Parsed(2, "mine", LineKind.OwnLine));
        await run.SubmitAndProcess(Parsed(3, Russian));
        store.Fail(new LineId(1, 100));

        run.Completion.SetResult(new PrepareResult.Ready());

        await WaitUntil(() => store.Count == 3);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    [InlineData(null)]
    public async Task LongOrUnestimatedDownloadShowsLinesPendingAtOnce(int? seconds)
    {
        await using var run = Downloading(seconds is { } value ? TimeSpan.FromSeconds(value) : null);
        await run.StartWith(Parsed(1, Russian));

        await run.SubmitAndProcess(Parsed(2, Russian));

        Assert.Equal([LineState.Pending, LineState.Pending], States());
        Assert.Empty(run.Clock.Timers);
    }

    [Fact]
    public async Task FailedDownloadEndsTheHold()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));
        await run.SubmitAndProcess(Parsed(2, Russian));

        run.Completion.SetResult(new PrepareResult.Unavailable("offline"));

        await WaitUntil(() => store.Count == 2 && States().All(state => state == LineState.Failed));
        Assert.Equal([1, 2], Sequences());
    }

    [Fact]
    public async Task OldestHeldLineReachingTheMaximumWaitEndsTheHoldForThatDownload()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));
        await run.SubmitAndProcess(Parsed(2, Russian), Parsed(3, Russian));
        var timer = Assert.Single(run.Clock.Timers);
        Assert.Equal(TimeSpan.FromSeconds(30), timer.DueTime);

        timer.Fire();

        Assert.Equal([1, 2, 3], Sequences());
        await run.SubmitAndProcess(Parsed(4, Russian));
        await WaitUntil(() => run.Engine.Prepares == 4);
        await run.SubmitAndProcess(Parsed(5, Russian));
        Assert.Equal([1, 2, 3, 4, 5], Sequences());
    }

    [Fact]
    public async Task HeldLinesAreReleasedOnDemand()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));
        await run.SubmitAndProcess(Parsed(2, Russian));

        run.Front.ReleaseHeld();

        Assert.Equal([LineState.Pending, LineState.Pending], States());
    }

    [Fact]
    public async Task SwitchingTranslationOffReleasesHeldLinesWhichAreStillTranslated()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));
        await run.SubmitAndProcess(Parsed(2, Russian));
        var detections = detector.Calls;

        run.Front.TranslationEnabled = false;

        Assert.Equal([LineState.Pending, LineState.Pending], States());
        run.Front.Submit(Parsed(3, Russian));
        await WaitUntil(() => store.Count == 3);
        Assert.Equal(detections, detector.Calls);
        run.Completion.SetResult(new PrepareResult.Ready());
        await WaitUntil(() => States().SequenceEqual(
            [LineState.Translated, LineState.Translated, LineState.PassThroughTranslationOff]));
        Assert.Equal(2, run.Engine.Translations);
    }

    [Fact]
    public async Task DisposalReleasesHeldLinesSoThatSessionEndCanFailThem()
    {
        await using var run = Downloading(ShortEstimate);
        await run.StartWith(Parsed(1, Russian));
        await run.SubmitAndProcess(Parsed(2, Russian));

        await run.Front.DisposeAsync();

        Assert.Equal(2, store.FailPending());
        Assert.Equal([1, 2], Sequences());
    }

    [Fact]
    public async Task TranslationSwitchedOnWhileRunningDetectsLaterLines()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
        var front = Front(translationEnabled: false);
        front.Submit(Parsed(1, Russian));
        await WaitUntil(() => store.Count == 1);

        front.TranslationEnabled = true;
        front.Submit(Parsed(2, Russian));
        await front.DisposeAsync();

        Assert.Equal([LineState.PassThroughTranslationOff, LineState.Pending], States());
        Assert.Single(handedOff);
    }

    [Fact]
    public async Task NamesImportedWhileRunningAreUsedByLaterLines()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
        var front = Front();
        front.Submit(Parsed(1, "Привет Ship4-ru Sys4"));
        await WaitUntil(() => store.Count == 1 && detector.Calls == 1);
        await WaitUntil(() => handedOff.Count == 1);

        new SdeImporter(SyntheticSde.Create(5, 5), new SdeImportOptions { MinimumShipTypes = 3, MinimumSolarSystems = 3 })
            .Import(database.Path, TestContext.Current.CancellationToken);
        front.Submit(Parsed(2, "Привет Ship4-ru Sys4"));
        await front.DisposeAsync();

        Assert.Contains("Ship", detector.Texts[0]);
        Assert.DoesNotContain("Ship", detector.Texts[1]);
        Assert.Empty(handedOff[0].Protected.Items);
        Assert.Equal(2, handedOff[1].Protected.Items.Count);
    }

    [Fact]
    public async Task NewDetectorIsUsedForLaterLinesAndTheOldOneDisposed()
    {
        var replacement = new StubDetector { Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic) };
        var front = Front();
        front.Submit(Parsed(1, Russian));

        front.UseDetector(replacement);
        front.Submit(Parsed(2, Russian));
        await front.DisposeAsync();

        Assert.Equal([LineState.LanguageUnknown, LineState.Pending], States());
        Assert.Equal(1, detector.Disposals);
        Assert.Equal(1, replacement.Disposals);
    }

    [Fact]
    public async Task DetectorOfferedAfterDisposalIsDisposed()
    {
        var front = Front();
        await front.DisposeAsync();
        var replacement = new StubDetector();

        front.UseDetector(replacement);

        Assert.Equal(1, replacement.Disposals);
    }

    [Fact]
    public async Task ConfiguredMaximumWaitAndConfidenceCutoffAreApplied()
    {
        detector.Result = new DetectionResult("ru", 0.6, TextScript.Cyrillic);
        var thresholds = SettingsDefaults.Thresholds with { MaximumWaitSeconds = 45, DetectionConfidenceCutoff = 0.7 };
        var strict = new PipelineFront(store, detector, database, "en", true, handedOff.Add, new FixedClock(), thresholds);
        strict.Submit(Parsed(1, Russian));
        await strict.DisposeAsync();
        detector.Result = new DetectionResult("ru", 0.8, TextScript.Cyrillic);
        var front = new PipelineFront(store, detector, database, "en", true, handedOff.Add, new FixedClock(), thresholds);
        front.Submit(Parsed(2, Russian));
        await front.DisposeAsync();

        Assert.Equal([LineState.LanguageUnknown, LineState.Pending], States());
        Assert.Equal(Now + TimeSpan.FromSeconds(45), store.Snapshot()[1].Deadline);
    }

    [Theory]
    [InlineData(LineKind.OwnLine)]
    [InlineData(LineKind.SystemMessage)]
    [InlineData(LineKind.Unparseable)]
    public async Task NonPilotLinesPassThroughWithoutDetection(LineKind kind)
    {
        var line = await RunOne(Parsed(1, Russian, kind));

        Assert.Equal(LineState.PassThrough, line.State);
        Assert.Equal(0, detector.Calls);
        Assert.Empty(handedOff);
    }

    [Fact]
    public async Task TranslationOffPassesOtherPilotLinesThroughWithoutDetection()
    {
        var line = await RunOne(Parsed(1, Russian), translationEnabled: false);

        Assert.Equal(LineState.PassThroughTranslationOff, line.State);
        Assert.Equal(0, detector.Calls);
        Assert.Empty(handedOff);
    }

    [Fact]
    public async Task LowConfidenceLineIsLanguageUnknown()
    {
        detector.Result = new DetectionResult("ru", 0.1, TextScript.Cyrillic);

        var line = await RunOne(Parsed(1, Russian));

        Assert.Equal(LineState.LanguageUnknown, line.State);
        Assert.Equal("?", LineLayout.Marker(line.State));
        Assert.Empty(handedOff);
    }

    [Fact]
    public async Task TargetLanguageLineIsSameLanguage()
    {
        detector.Result = new DetectionResult("en", 0.95, TextScript.Latin);

        var line = await RunOne(Parsed(1, "hello there friend"));

        Assert.Equal(LineState.SameLanguage, line.State);
        Assert.Null(LineLayout.Badge(line));
        Assert.Null(LineLayout.Marker(line.State));
        Assert.Empty(handedOff);
    }

    [Fact]
    public async Task ForeignLanguageLineIsPendingWithBadgeDeadlineAndHandOff()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);

        var line = await RunOne(Parsed(1, Russian));

        Assert.Equal(LineState.Pending, line.State);
        Assert.Equal("ru", line.LanguageCode);
        Assert.Equal("RU", LineLayout.Badge(line));
        Assert.Equal("…", LineLayout.Marker(line.State));
        Assert.Equal(Now + TimeSpan.FromSeconds(30), line.Deadline);
        var pending = Assert.Single(handedOff);
        Assert.Equal(line.LineId, pending.Line.LineId);
        Assert.Equal("ru", pending.SourceLanguage);
        Assert.Equal("en", pending.TargetLanguage);
    }

    [Fact]
    public async Task HandedOffLineCarriesItsProtectedTokens()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);

        await RunOne(Parsed(1, "Привет Ship0-ru http://example.com/x"));

        var pending = Assert.Single(handedOff);
        Assert.Equal("Привет [[1]] [[0]]", pending.Protected.Text);
        Assert.Equal(2, pending.Protected.Items.Count);
        Assert.Contains("http://example.com/x", pending.Protected.Items);
    }

    [Fact]
    public async Task ShipNamesFromTheDatabaseAreKeptOutOfDetection()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);

        await RunOne(Parsed(1, "Привет Ship0-ru"));

        Assert.DoesNotContain("Ship0-ru", detector.Texts.Single());
    }

    [Fact]
    public async Task MissingReferenceDatabaseStillDetectsAndHandsOff()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
        var front = Front(reference: new ReferenceDatabase(Path.Combine(directory, "none.db")));

        front.Submit(Parsed(1, Russian));
        await front.DisposeAsync();

        Assert.Equal(LineState.Pending, Assert.Single(store.Snapshot()).State);
        Assert.Single(handedOff);
    }

    [Fact]
    public async Task BurstKeepsArrivalOrder()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
        var front = Front();
        LineKind[] kinds = [LineKind.OtherPilot, LineKind.OwnLine, LineKind.SystemMessage, LineKind.Unparseable];

        for (var i = 1; i <= 400; i++)
        {
            front.Submit(Parsed(i, Russian, kinds[i % kinds.Length]));
        }

        await front.DisposeAsync();

        Assert.Equal(Enumerable.Range(1, 400), store.Snapshot().Select(line => line.LineId.Sequence));
        Assert.Equal(
            store.Snapshot().Where(line => line.State == LineState.Pending).Select(line => line.LineId),
            handedOff.Select(pending => pending.Line.LineId));
    }

    [Fact]
    public async Task DetectorFaultIsReportedAndLaterLinesStillRun()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
        detector.ThrowOnce = true;
        var faults = new List<SessionFault>();
        var front = Front();
        front.Faulted += faults.Add;

        front.Submit(Parsed(1, Russian));
        front.Submit(Parsed(2, Russian));
        await front.DisposeAsync();

        var fault = Assert.Single(faults);
        Assert.Equal(PipelineFront.Component, fault.Component);
        Assert.Equal(nameof(InvalidOperationException), fault.ExceptionType);
        var lines = store.Snapshot();
        Assert.Equal([1, 2], lines.Select(line => line.LineId.Sequence));
        Assert.Equal(LineState.LanguageUnknown, lines[0].State);
        Assert.Equal(LineState.Pending, lines[1].State);
    }

    [Fact]
    public async Task HandOffFaultFailsTheStrandedPendingLine()
    {
        detector.Result = new DetectionResult("ru", 0.9, TextScript.Cyrillic);
        var faults = new List<SessionFault>();
        var front = new PipelineFront(store, detector, database, "en", true, _ => throw new InvalidOperationException("hand-off"), new FixedClock());
        front.Faulted += faults.Add;

        front.Submit(Parsed(1, Russian));
        await front.DisposeAsync();

        Assert.Single(faults);
        Assert.Equal(LineState.Failed, Assert.Single(store.Snapshot()).State);
    }

    [Fact]
    public async Task DetectorIsDisposedAtShutdownOnly()
    {
        var front = Front();
        front.Submit(Parsed(1, "hello", LineKind.OwnLine));
        Assert.Equal(0, detector.Disposals);

        await front.DisposeAsync();
        await front.DisposeAsync();

        Assert.Equal(1, detector.Disposals);
    }

    private sealed class HoldClock : TimeProvider
    {
        public ConcurrentQueue<HoldTimer> Timers { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new HoldTimer(() => callback(state), dueTime);
            Timers.Enqueue(timer);
            return timer;
        }
    }

    private sealed class HoldTimer(Action fire, TimeSpan dueTime) : ITimer
    {
        public TimeSpan DueTime { get; } = dueTime;

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DownloadingEngine(Task<PrepareResult> download) : IEngine
    {
        private int prepares;
        private int translations;

        public int Prepares => Volatile.Read(ref prepares);

        public int Translations => Volatile.Read(ref translations);

        public EngineDescription Describe() => new("Stub", EngineLocality.Local, "characters", false, 1);

        public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Interlocked.Increment(ref prepares);
            return Task.FromResult<PrepareResult>(
                download.IsCompleted ? new PrepareResult.Ready() : new PrepareResult.NeedsDownload(1000, download));
        }

        public Task<TranslationResult> Translate(string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Interlocked.Increment(ref translations);
            return Task.FromResult(TranslationResult.Success(protectedText));
        }

        public Task Release() => Task.CompletedTask;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StubDetector : ILanguageDetector, IDisposable
    {
        private int calls;
        private int disposals;

        public DetectionResult Result { get; set; } = DetectionResult.Unknown();

        public bool ThrowOnce { get; set; }

        public int Calls => Volatile.Read(ref calls);

        public int Disposals => Volatile.Read(ref disposals);

        public List<string> Texts { get; } = [];

        public bool IsReady => true;

        public DetectionResult Detect(string text)
        {
            Interlocked.Increment(ref calls);
            Texts.Add(text);
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("stub");
            }

            return Result;
        }

        public void Dispose() => Interlocked.Increment(ref disposals);
    }
}
