using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.Pipeline;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Routing;
using SayWhat.Core.Settings;
using SayWhat.Core.TermProtection;
using SayWhat.Engines.Lite;
using SayWhat.Platform.Windows;

namespace SayWhat.Tests.Pipeline;

[Collection(SerialTimingCollection.Name)]
public sealed class TranslationQueueTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly EngineSettings Lite = new("Lite", EngineType.Lite, 20);

    private readonly SessionLineStore store = new();
    private readonly StubEngine engine = new();
    private readonly List<TranslateOutcome> outcomes = [];
    private readonly string directory = Path.Combine(Path.GetTempPath(), "saywhat-translate-" + Guid.NewGuid().ToString("N"));

    public TranslationQueueTests()
    {
        Directory.CreateDirectory(directory);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private TranslationQueue Queue(
        ThresholdSettings? thresholds = null,
        DiagnosticsLog? diagnostics = null,
        TimeProvider? clock = null,
        params EngineSettings[] entries)
    {
        var queue = new TranslationQueue(
            store,
            new RulesEngine(entries.Length > 0 ? entries : [Lite]),
            new Dictionary<string, IEngine> { [Lite.Name] = engine },
            thresholds ?? SettingsDefaults.Thresholds,
            diagnostics,
            clock);
        queue.Completed += outcome =>
        {
            lock (outcomes)
            {
                outcomes.Add(outcome);
            }
        };
        return queue;
    }

    private async Task Settled(int count) => await WaitUntil(() =>
    {
        lock (outcomes)
        {
            return outcomes.Count >= count;
        }
    });

    private PendingTranslation Pending(int sequence, string text = "hallo", TimeSpan? deadline = null, string source = "de")
    {
        var protectedLine = TermProtector.Protect(text, source, "en");
        var line = new Line(
            new LineId(sequence, sequence * 100L),
            "2026.01.01 12:00:00",
            Now,
            "Pilot",
            LineKind.OtherPilot,
            text,
            source,
            0.9,
            LineState.Pending,
            null,
            DateTimeOffset.UtcNow + (deadline ?? TimeSpan.FromMinutes(5)));
        store.Add(line);
        return new PendingTranslation(line, protectedLine, source, "en");
    }

    private Line Stored(PendingTranslation pending)
    {
        Assert.True(store.TryGet(pending.Line.LineId, out var line));
        return line;
    }

    [Fact]
    public async Task Success_RestoresAndBackFillsInPlace()
    {
        var first = Pending(1, "hallo https://example.com/a");
        var second = Pending(2, "welt");
        engine.Respond = text => TranslationResult.Success(text.Replace("hallo", "hello").Replace("welt", "world"));
        var stage = Queue();

        stage.Submit(first);
        stage.Submit(second);
        await Settled(2);
        await stage.DisposeAsync();

        var lines = store.Snapshot();
        Assert.Equal([1, 2], lines.Select(line => line.LineId.Sequence).ToArray());
        Assert.Equal(LineState.Translated, lines[0].State);
        Assert.Equal("hello https://example.com/a", lines[0].TranslatedText);
        Assert.Equal("world", lines[1].TranslatedText);
        Assert.Equal(["hallo [[0]]", "welt"], engine.Requests.ToArray());
        Assert.Equal([1, 2], outcomes.Select(outcome => outcome.LineId.Sequence).ToArray());
    }

    [Fact]
    public async Task RestoreBadResponse_FailsTheLine()
    {
        var pending = Pending(1, "hallo https://example.com/a");
        engine.Respond = _ => TranslationResult.Success("hello without placeholder");
        var stage = Queue();

        stage.Submit(pending);
        await Settled(1);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(pending).State);
        Assert.Null(Stored(pending).TranslatedText);
        Assert.Equal(EngineErrorCategory.BadResponse, Assert.Single(outcomes).Error);
    }

    [Theory]
    [InlineData(EngineErrorCategory.Unavailable)]
    [InlineData(EngineErrorCategory.Quota)]
    [InlineData(EngineErrorCategory.Cap)]
    [InlineData(EngineErrorCategory.NoModel)]
    [InlineData(EngineErrorCategory.Authentication)]
    [InlineData(EngineErrorCategory.BadResponse)]
    [InlineData(EngineErrorCategory.Timeout)]
    public async Task EveryEngineErrorCategory_FailsTheLine(EngineErrorCategory category)
    {
        var pending = Pending(1);
        engine.Respond = _ => TranslationResult.Failure(category, "x");
        var stage = Queue();

        stage.Submit(pending);
        await Settled(1);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(pending).State);
        var outcome = Assert.Single(outcomes);
        Assert.Equal(LineState.Failed, outcome.State);
        Assert.Equal(category, outcome.Error);
    }

    [Fact]
    public async Task PrepareNoModel_FailsWithNoModelAndNeverTranslates()
    {
        var pending = Pending(1);
        engine.Prepared = new PrepareResult.NoModel();
        var stage = Queue();

        stage.Submit(pending);
        await Settled(1);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(pending).State);
        Assert.Equal(EngineErrorCategory.NoModel, Assert.Single(outcomes).Error);
        Assert.Empty(engine.Requests);
    }

    [Fact]
    public async Task DeadlinePassedWhileTranslating_FailsTheLineCancelsAndDiscardsTheLateResult()
    {
        var late = new TaskCompletionSource<TranslationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Pending = late;
        var slow = Pending(1, deadline: TimeSpan.FromMilliseconds(150));
        var next = Pending(2);
        var stage = Queue();

        stage.Submit(slow);
        stage.Submit(next);
        await WaitUntil(() => Stored(slow).State == LineState.Failed);
        engine.Pending = null;
        Assert.Single(engine.Requests);
        late.SetResult(TranslationResult.Success("late"));
        await Settled(2);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(slow).State);
        Assert.Null(Stored(slow).TranslatedText);
        Assert.True(engine.CancelledRequests >= 1);
        Assert.Equal(LineState.Translated, Stored(next).State);
        Assert.Equal(EngineErrorCategory.Timeout, outcomes[0].Error);
    }

    [Fact]
    public async Task DeadlineAlreadyPassed_FailsWithoutCallingTheEngine()
    {
        var pending = Pending(1, deadline: TimeSpan.FromSeconds(-1));
        var stage = Queue();

        stage.Submit(pending);
        await Settled(1);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(pending).State);
        Assert.Empty(engine.Requests);
        Assert.Equal(0, engine.Prepares);
    }

    [Fact]
    public async Task ResultAfterTheLineFailed_NeverChangesIt()
    {
        var pending = Pending(1);
        var gate = new TaskCompletionSource<TranslationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Pending = gate;
        var stage = Queue();

        stage.Submit(pending);
        await WaitUntil(() => engine.Requests.Count == 1);
        store.Update(pending.Line.LineId, line => line with { State = LineState.Failed });
        engine.Pending = null;
        var next = Pending(2);
        stage.Submit(next);
        gate.SetResult(TranslationResult.Success("hello"));
        await Settled(1);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(pending).State);
        Assert.Null(Stored(pending).TranslatedText);
        Assert.Equal(next.Line.LineId, Assert.Single(outcomes).LineId);
    }

    [Fact]
    public async Task ReleaseIsCalledOnceOnDispose()
    {
        var stage = Queue();

        await stage.DisposeAsync();
        await stage.DisposeAsync();

        Assert.Equal(1, engine.Releases);
    }

    [Fact]
    public async Task EngineException_RaisesFaultFailsTheLineAndKeepsGoing()
    {
        var first = Pending(1);
        var second = Pending(2);
        var calls = 0;
        engine.Respond = text => ++calls == 1 ? throw new InvalidOperationException() : TranslationResult.Success(text);
        var faults = new List<SessionFault>();
        var stage = Queue();
        stage.Faulted += faults.Add;

        stage.Submit(first);
        stage.Submit(second);
        await Settled(2);
        await stage.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(first).State);
        Assert.Equal(LineState.Translated, Stored(second).State);
        var fault = Assert.Single(faults);
        Assert.Equal(TranslationQueue.Component, fault.Component);
    }

    [Fact]
    public async Task LinesDispatchInArrivalOrderUpToTheParallelLimitAndKeepTheirPlace()
    {
        engine.Limit = 2;
        engine.Gated = true;
        var lines = Enumerable.Range(1, 4).Select(number => Pending(number, $"line{number}")).ToList();
        var queue = Queue();

        lines.ForEach(line => queue.Submit(line));
        await WaitUntil(() => engine.Requests.Count == 2);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(["line1", "line2"], engine.Requests.Order().ToArray());

        engine.Finish("line2");
        await WaitUntil(() => engine.Requests.Count == 3);
        Assert.Equal("line3", engine.Requests.Last());
        engine.Finish("line3");
        await WaitUntil(() => engine.Requests.Count == 4);
        engine.Finish("line4");
        engine.Finish("line1");
        await Settled(4);
        await queue.DisposeAsync();

        Assert.Equal([1, 2, 3, 4], store.Snapshot().Select(line => line.LineId.Sequence).ToArray());
        Assert.Equal(["LINE1", "LINE2", "LINE3", "LINE4"], store.Snapshot().Select(line => line.TranslatedText!).ToArray());
    }

    [Fact]
    public async Task ConfiguredMaximumWaitFailsDispatchedAndWaitingLinesAndRecordsTheDispatchedOne()
    {
        engine.Gated = true;
        var diagnostics = new DiagnosticsLog(directory, TimeSpan.FromDays(1));
        var first = Pending(1, "one");
        var second = Pending(2, "two");
        var clock = new ManualClock();
        var queue = Queue(SettingsDefaults.Thresholds with { MaximumWaitSeconds = 1 }, diagnostics, clock);

        queue.Submit(first);
        queue.Submit(second);
        await WaitUntil(() => engine.Requests.Count == 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Fire(0);
        clock.Fire(1);
        await Settled(2);
        engine.Finish("one");
        await queue.DisposeAsync();
        diagnostics.Flush();

        Assert.Equal(LineState.Failed, Stored(first).State);
        Assert.Equal(LineState.Failed, Stored(second).State);
        Assert.Equal(["one"], engine.Requests.ToArray());
        Assert.All(outcomes, outcome => Assert.Equal(EngineErrorCategory.Timeout, outcome.Error));
        Assert.Contains("Engine Lite: Timeout: maximum wait passed", File.ReadAllText(diagnostics.FilePath));
    }

    [Fact]
    public async Task ALinePastItsDeadlineIsNotDispatchedBeforeItsTimerRuns()
    {
        engine.Gated = true;
        var clock = new ManualClock();
        var first = Pending(1, "one");
        var second = Pending(2, "two");
        var third = Pending(3, "three");
        var queue = Queue(SettingsDefaults.Thresholds with { MaximumWaitSeconds = 1 }, clock: clock);

        queue.Submit(first);
        queue.Submit(second);
        await WaitUntil(() => engine.Requests.Count == 1);
        clock.Advance(TimeSpan.FromSeconds(1));
        queue.Submit(third);
        clock.Fire(0);
        await WaitUntil(() => engine.Requests.Count == 2);

        Assert.Equal(["one", "three"], engine.Requests.ToArray());
        clock.Fire(1);
        Assert.Equal(LineState.Failed, Stored(second).State);
        await queue.DisposeAsync();
    }

    [Fact]
    public async Task ALineWhoseDeadlinePassesWhilePreparingIsNotSentToTheEngine()
    {
        var clock = new ManualClock();
        engine.PrepareFor = _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            return new PrepareResult.Ready();
        };
        var pending = Pending(1);
        var queue = Queue(SettingsDefaults.Thresholds with { MaximumWaitSeconds = 1 }, clock: clock);

        queue.Submit(pending);
        await Settled(1);
        await queue.DisposeAsync();

        Assert.Empty(engine.Requests);
        Assert.Equal(LineState.Failed, Stored(pending).State);
        Assert.Equal(EngineErrorCategory.Timeout, Assert.Single(outcomes).Error);
    }

    [Fact]
    public async Task FullQueueFailsTheOldestWaitingLinesAndNeverSendsThem()
    {
        engine.Gated = true;
        var lines = Enumerable.Range(1, 5).Select(number => Pending(number, $"line{number}")).ToList();
        var queue = Queue(SettingsDefaults.Thresholds with { QueueLength = 2 });

        queue.Submit(lines[0]);
        await WaitUntil(() => engine.Requests.Count == 1);
        lines.Skip(1).ToList().ForEach(line => queue.Submit(line));

        Assert.Equal(
            [LineState.Pending, LineState.Failed, LineState.Failed, LineState.Pending, LineState.Pending],
            lines.Select(line => Stored(line).State).ToArray());
        foreach (var number in new[] { 1, 4, 5 })
        {
            await WaitUntil(() => engine.Requests.Contains($"line{number}"));
            engine.Finish($"line{number}");
        }

        await Settled(5);
        await queue.DisposeAsync();
        Assert.Equal(["line1", "line4", "line5"], engine.Requests.ToArray());
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("no model")]
    [InlineData("unavailable")]
    [InlineData("fault")]
    public async Task DownloadKeepsLinesPendingUntilItEnds(string ending)
    {
        var download = new TaskCompletionSource<PrepareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.PrepareFor = source => source == "de"
            ? new PrepareResult.NeedsDownload(1, download.Task)
            : new PrepareResult.Ready();
        var first = Pending(1, "one");
        var second = Pending(2, "two");
        var other = Pending(3, "three", source: "ru");
        var queue = Queue();

        queue.Submit(first);
        queue.Submit(second);
        queue.Submit(other);
        await Settled(1);

        Assert.Equal(LineState.Translated, Stored(other).State);
        Assert.Equal(LineState.Pending, Stored(first).State);
        Assert.Equal(LineState.Pending, Stored(second).State);
        switch (ending)
        {
            case "ready":
                download.SetResult(new PrepareResult.Ready());
                break;
            case "no model":
                download.SetResult(new PrepareResult.NoModel());
                break;
            case "unavailable":
                download.SetResult(new PrepareResult.Unavailable("disk"));
                break;
            default:
                download.SetException(new IOException());
                break;
        }

        await Settled(3);
        await queue.DisposeAsync();

        var ready = ending == "ready";
        Assert.Equal(ready ? LineState.Translated : LineState.Failed, Stored(first).State);
        Assert.Equal(ready ? LineState.Translated : LineState.Failed, Stored(second).State);
        Assert.Equal(ready ? ["three", "one", "two"] : ["three"], engine.Requests.ToArray());
        EngineErrorCategory? expected = ready ? null
            : ending == "no model" ? EngineErrorCategory.NoModel : EngineErrorCategory.Unavailable;
        Assert.All(outcomes.Skip(1), outcome => Assert.Equal(expected, outcome.Error));
    }

    [Fact]
    public async Task LinesWaitingForADownloadCountTowardsTheQueueLength()
    {
        var download = new TaskCompletionSource<PrepareResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.PrepareFor = _ => new PrepareResult.NeedsDownload(1, download.Task);
        var lines = Enumerable.Range(1, 3).Select(number => Pending(number)).ToList();
        var queue = Queue(SettingsDefaults.Thresholds with { QueueLength = 2 });

        lines.ForEach(line => queue.Submit(line));
        await Settled(1);

        Assert.Equal(
            [LineState.Failed, LineState.Pending, LineState.Pending],
            lines.Select(line => Stored(line).State).ToArray());
        await queue.DisposeAsync();
    }

    [Fact]
    public async Task NoLiteEntryFailsTheLineWithoutCallingAnEngine()
    {
        var pending = Pending(1);
        var queue = Queue(entries: new EngineSettings("Cloud", EngineType.CloudTranslation, 10));

        queue.Submit(pending);
        await queue.DisposeAsync();

        Assert.Equal(LineState.Failed, Stored(pending).State);
        Assert.Equal(0, engine.Prepares);
    }

    [Fact]
    public async Task EngineFailureIsRecordedInDiagnosticsWithoutTheLineText()
    {
        engine.Respond = _ => TranslationResult.Failure(EngineErrorCategory.Quota, "limit reached");
        var diagnostics = new DiagnosticsLog(directory, TimeSpan.FromDays(1));
        var queue = Queue(diagnostics: diagnostics);

        queue.Submit(Pending(1, "geheimnis"));
        await Settled(1);
        await queue.DisposeAsync();
        diagnostics.Flush();

        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains("Engine Lite: Quota: engine request failed", text);
        Assert.DoesNotContain("geheimnis", text);
    }

    [Theory]
    [InlineData("translate", "Engine Lite: Unavailable: engine request failed")]
    [InlineData("prepare", "Engine Lite: Unavailable: engine could not prepare")]
    [InlineData("download", "Engine Lite: Unavailable: engine could not prepare")]
    public async Task EngineDetailNeverReachesDiagnostics(string stage, string expected)
    {
        const string detail = @"Load failed for C:\Users\SomeName\AppData\Local\SayWhat\Models\model.onnx";
        switch (stage)
        {
            case "translate":
                engine.Respond = _ => TranslationResult.Failure(EngineErrorCategory.Unavailable, detail);
                break;
            case "prepare":
                engine.Prepared = new PrepareResult.Unavailable(detail);
                break;
            default:
                engine.Prepared = new PrepareResult.NeedsDownload(
                    1, Task.FromResult<PrepareResult>(new PrepareResult.Unavailable(detail)));
                break;
        }

        var diagnostics = new DiagnosticsLog(directory, TimeSpan.FromDays(1));
        var queue = Queue(diagnostics: diagnostics);

        queue.Submit(Pending(1));
        await Settled(1);
        await queue.DisposeAsync();
        diagnostics.Flush();

        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains(expected, text);
        Assert.DoesNotContain("SomeName", text);
        Assert.DoesNotContain("model.onnx", text);
    }

    [Fact]
    public async Task DisposeFailsEveryOwnedLineAtOnceAndRefusesLaterOnes()
    {
        engine.Gated = true;
        var first = Pending(1, "one");
        var second = Pending(2, "two");
        var queue = Queue();
        queue.Submit(first);
        queue.Submit(second);
        await WaitUntil(() => engine.Requests.Count == 1);

        await queue.DisposeAsync();
        engine.Finish("one");

        Assert.Equal(LineState.Failed, Stored(first).State);
        Assert.Equal(LineState.Failed, Stored(second).State);
        Assert.False(queue.Submit(first));
        Assert.Equal(["one"], engine.Requests.ToArray());
    }

    [Fact]
    public async Task LineAlreadyFailedElsewhereIsNeverSent()
    {
        engine.Gated = true;
        var first = Pending(1, "one");
        var second = Pending(2, "two");
        var third = Pending(3, "three");
        var queue = Queue();
        queue.Submit(first);
        queue.Submit(second);
        queue.Submit(third);
        await WaitUntil(() => engine.Requests.Count == 1);

        store.Fail(second.Line.LineId);
        engine.Finish("one");
        await WaitUntil(() => engine.Requests.Count == 2);

        Assert.Equal(["one", "three"], engine.Requests.ToArray());
        await queue.DisposeAsync();
    }

    [Fact]
    public async Task Live_FrontAndQueueWithTheLiteEngineTranslateAGermanLineKeepingASystemName()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SAYWHAT_FETCH_TEST_MODELS") == "1", "live checks are opt-in");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SAYWHAT_FETCH_TEST_SDE") == "1", "live checks are opt-in");
        var cache = await SdeTestCache.TryGetAsync();
        Assert.SkipUnless(cache is not null, "SDE cache absent");
        using var live = await LiveModelFolder.CreateAsync("saywhat-translate-live-", ["de-en"]);
        Assert.SkipUnless(live is not null, "model files not in the local test cache");

        var databasePath = Path.Combine(directory, "live.db");
        new SdeImporter(new DirectorySdeSource(cache!)).Import(databasePath, TestContext.Current.CancellationToken);
        var reference = new ReferenceDatabase(databasePath);

        var detectorPath = Path.Combine(directory, "lid.176.ftz");
        using (var client = new HttpClient())
        {
            await File.WriteAllBytesAsync(
                detectorPath,
                await client.GetByteArrayAsync("https://dl.fbaipublicfiles.com/fasttext/supervised-models/lid.176.ftz", TestContext.Current.CancellationToken),
                TestContext.Current.CancellationToken);
        }

        using var httpClient = new HttpClient();
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        var liteEngine = new LiteEngine(
            new ModelFolder(live.Root, LiteEngine.RequiredFiles),
            new XenovaModelCatalogue(httpClient),
            () => host,
            LitePairTranslator.Load,
            TimeSpan.FromSeconds(120));

        var liveStore = new SessionLineStore();
        var translate = new TranslationQueue(
            liveStore,
            new RulesEngine([Lite]),
            new Dictionary<string, IEngine> { [Lite.Name] = liteEngine },
            SettingsDefaults.Thresholds with { MaximumWaitSeconds = 120 });
        var front = new PipelineFront(
            liveStore,
            new FastTextLanguageDetector(detectorPath),
            reference,
            "en",
            true,
            pending => translate.Submit(pending));
        var parsed = new ParsedLine(
            new LineId(1, 100),
            "2026.01.01 12:00:00",
            Now,
            "Pilot",
            LineKind.OtherPilot,
            "Wir treffen uns heute Abend in Jita am Sammelpunkt und fliegen gemeinsam zum Ziel");

        front.Submit(parsed);
        await front.DisposeAsync();
        await WaitUntil(() => liveStore.Snapshot().All(stored => LineStates.IsFinal(stored.State)));
        await translate.DisposeAsync();

        var line = Assert.Single(liveStore.Snapshot());
        Assert.Equal(LineState.Translated, line.State);
        Assert.Contains("Jita", line.TranslatedText);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by) => now += by;

        public void Fire(int created) => timers[created].Fire();

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private bool disposed;

            public void Fire()
            {
                if (!disposed)
                {
                    callback(state);
                }
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => !disposed;

            public void Dispose() => disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class StubEngine : IEngine
    {
        private int releases;
        private int prepares;
        private int cancelled;

        public Func<string, TranslationResult> Respond { get; set; } = text => TranslationResult.Success(text);

        public PrepareResult Prepared { get; set; } = new PrepareResult.Ready();

        public TaskCompletionSource<TranslationResult>? Pending { get; set; }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> gates = new();

        public int Limit { get; set; } = 1;

        public bool Gated { get; set; }

        public Func<string, PrepareResult>? PrepareFor { get; set; }

        public void Finish(string text) => Gate(text).TrySetResult();

        private TaskCompletionSource Gate(string text) =>
            gates.GetOrAdd(text, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

        public int Releases => releases;

        public int Prepares => prepares;

        public int CancelledRequests => cancelled;

        public EngineDescription Describe() => new("Stub", EngineLocality.Local, "characters", false, Limit);

        public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Interlocked.Increment(ref prepares);
            return Task.FromResult(PrepareFor?.Invoke(sourceLanguage) ?? Prepared);
        }

        public async Task<TranslationResult> Translate(string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation)
        {
            Requests.Enqueue(protectedText);
            var gate = Pending;
            if (gate is not null)
            {
                cancellation.Register(() => Interlocked.Increment(ref cancelled));
                return await gate.Task;
            }

            if (Gated)
            {
                await Gate(protectedText).Task.WaitAsync(cancellation);
                return TranslationResult.Success(protectedText.ToUpperInvariant());
            }

            return Respond(protectedText);
        }

        public Task Release()
        {
            Interlocked.Increment(ref releases);
            return Task.CompletedTask;
        }
    }
}
