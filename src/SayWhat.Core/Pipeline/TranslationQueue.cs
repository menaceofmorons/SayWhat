using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Routing;
using SayWhat.Core.Settings;
using SayWhat.Core.TermProtection;

namespace SayWhat.Core.Pipeline;

public sealed class TranslationQueue : IAsyncDisposable
{
    public const string Component = "TranslationQueue";

    private const string MaximumWaitCause = "maximum wait passed";
    private const string RequestFailedCause = "engine request failed";
    private const string PrepareFailedCause = "engine could not prepare";

    private readonly LineHold lines;
    private readonly RulesEngine rules;
    private readonly IReadOnlyDictionary<string, IEngine> engines;
    private readonly TimeSpan maximumWait;
    private readonly int queueLength;
    private readonly DiagnosticsLog? diagnostics;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private readonly Dictionary<string, Lane> lanes = new(StringComparer.Ordinal);
    private readonly HashSet<Item> inFlight = [];
    private long arrivals;
    private bool disposed;

    public TranslationQueue(
        SessionLineStore store,
        RulesEngine rules,
        IReadOnlyDictionary<string, IEngine> engines,
        ThresholdSettings thresholds,
        DiagnosticsLog? diagnostics = null,
        TimeProvider? clock = null)
    {
        lines = LineHold.For(store ?? throw new ArgumentNullException(nameof(store)));
        this.rules = rules ?? throw new ArgumentNullException(nameof(rules));
        this.engines = engines ?? throw new ArgumentNullException(nameof(engines));
        ArgumentNullException.ThrowIfNull(thresholds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thresholds.MaximumWaitSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(thresholds.QueueLength);
        maximumWait = TimeSpan.FromSeconds(thresholds.MaximumWaitSeconds);
        queueLength = thresholds.QueueLength;
        this.diagnostics = diagnostics;
        this.clock = clock ?? TimeProvider.System;
    }

    public event Action<SessionFault>? Faulted;

    public event Action<TranslateOutcome>? Completed;

    public event Action<ModelDownload>? DownloadStarted;

    public bool Submit(PendingTranslation pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var settled = new List<Settlement>();
        lock (gate)
        {
            if (disposed)
            {
                return false;
            }

            Accept(pending, settled);
        }

        settled.ForEach(Conclude);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        List<Item> abandoned;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            abandoned = lanes.Values.SelectMany(lane => lane.Waiting.Values).Concat(inFlight)
                .Where(Retire)
                .OrderBy(item => item.Order)
                .ToList();
            foreach (var lane in lanes.Values)
            {
                lane.Waiting.Clear();
            }
        }

        foreach (var item in abandoned)
        {
            Cancel(item);
            Conclude(new Settlement(item.Pending, null, null));
        }

        foreach (var engine in engines.Values.Distinct())
        {
            try
            {
                await engine.Release().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RaiseFault(exception);
            }
        }
    }

    private void Accept(PendingTranslation pending, List<Settlement> settled)
    {
        var now = clock.GetUtcNow();
        var latest = now + maximumWait;
        var deadline = pending.Line.Deadline is { } own && own < latest ? own : latest;
        var name = rules.Resolve();
        if (name is null || !engines.TryGetValue(name, out var engine))
        {
            settled.Add(new Settlement(pending, null, null));
            return;
        }

        if (deadline <= now)
        {
            settled.Add(new Settlement(pending, null, EngineErrorCategory.Timeout));
            return;
        }

        if (!lanes.TryGetValue(name, out var lane))
        {
            try
            {
                lane = new Lane(name, engine, Math.Max(1, engine.Describe().MaxParallelRequests));
            }
            catch (Exception exception)
            {
                RaiseFault(exception);
                settled.Add(new Settlement(pending, null, EngineErrorCategory.Unavailable, name, exception.GetType().Name));
                return;
            }

            lanes.Add(name, lane);
        }

        var item = new Item(++arrivals, pending, lane, deadline);
        item.Timer = clock.CreateTimer(_ => Expire(item), null, deadline - now, Timeout.InfiniteTimeSpan);
        lane.Waiting.Add(item.Order, item);
        Pump(lane);
        Trim(settled);
    }

    private void Pump(Lane lane)
    {
        while (!disposed && lane.Running < lane.Limit
            && lane.Waiting.Values.FirstOrDefault(item => item.Download is null or { IsCompleted: true }
                && item.Deadline > clock.GetUtcNow()) is { } next)
        {
            lane.Waiting.Remove(next.Order);
            lane.Running++;
            inFlight.Add(next);
            _ = Task.Run(() => ProcessAsync(next));
        }
    }

    private void Trim(List<Settlement> settled)
    {
        while (lanes.Values.Sum(lane => lane.Waiting.Count) > queueLength)
        {
            var oldest = lanes.Values
                .Where(lane => lane.Waiting.Count > 0)
                .Select(lane => lane.Waiting.Values.First())
                .MinBy(item => item.Order)!;
            oldest.Lane.Waiting.Remove(oldest.Order);
            Retire(oldest);
            settled.Add(new Settlement(oldest.Pending, null, null));
        }
    }

    private async Task ProcessAsync(Item item)
    {
        Task<PrepareResult>? parkedOn = null;
        try
        {
            if (!lines.TryGet(item.Pending.Line.LineId, out var line) || line.State != LineState.Pending)
            {
                RetireLocked(item);
                return;
            }

            var settlement = await RequestAsync(item).ConfigureAwait(false);
            if (settlement is null)
            {
                parkedOn = item.Download;
            }
            else if (RetireLocked(item))
            {
                Conclude(settlement);
            }
        }
        catch (OperationCanceledException) when (item.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            RaiseFault(exception);
            if (RetireLocked(item))
            {
                Conclude(new Settlement(
                    item.Pending, null, EngineErrorCategory.Unavailable, item.Lane.Name, exception.GetType().Name));
            }
        }
        finally
        {
            Vacate(item, parkedOn);
        }
    }

    private void Vacate(Item item, Task<PrepareResult>? parkedOn)
    {
        var settled = new List<Settlement>();
        var lane = item.Lane;
        lock (gate)
        {
            inFlight.Remove(item);
            lane.Running--;
            if (parkedOn is not null && !item.Done)
            {
                lane.Waiting.Add(item.Order, item);
            }

            Pump(lane);
            Trim(settled);
        }

        settled.ForEach(Conclude);
        parkedOn?.ContinueWith(
            _ => DownloadEnded(lane),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private async Task<Settlement?> RequestAsync(Item item)
    {
        var pending = item.Pending;
        var engine = item.Lane.Engine;
        var token = item.Cancellation.Token;
        if (item.Download is null)
        {
            var prepared = await engine.Prepare(pending.SourceLanguage, pending.TargetLanguage, token).ConfigureAwait(false);
            if (prepared is PrepareResult.NeedsDownload { Completion: { } completion } needed)
            {
                item.Download = completion;
                if (!completion.IsCompleted)
                {
                    RaiseDownloadStarted(new ModelDownload(pending.SourceLanguage, pending.TargetLanguage, needed.SizeBytes, completion));
                    return null;
                }
            }
            else if (prepared is not PrepareResult.Ready)
            {
                return NotPrepared(item, prepared);
            }
        }

        if (item.Download is { } download)
        {
            var downloaded = await download.ConfigureAwait(false);
            if (downloaded is not PrepareResult.Ready)
            {
                return NotPrepared(item, downloaded);
            }
        }

        if (item.Deadline <= clock.GetUtcNow())
        {
            Expire(item);
        }

        token.ThrowIfCancellationRequested();
        var result = await engine
            .Translate(pending.Protected.Text, pending.SourceLanguage, pending.TargetLanguage, token)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return new Settlement(pending, null, result.Error!.Category, item.Lane.Name, RequestFailedCause);
        }

        var restored = TermProtector.Restore(pending.Protected, result.Text);
        return restored.IsSuccess
            ? new Settlement(pending, restored.Text, null)
            : new Settlement(pending, null, restored.Error!.Category, item.Lane.Name, restored.Error.Detail);
    }

    private static Settlement NotPrepared(Item item, PrepareResult prepared)
    {
        var (category, cause) = prepared switch
        {
            PrepareResult.NoModel => (EngineErrorCategory.NoModel, (string?)null),
            PrepareResult.Unavailable => (EngineErrorCategory.Unavailable, PrepareFailedCause),
            _ => (EngineErrorCategory.Unavailable, "model not downloaded"),
        };
        return new Settlement(item.Pending, null, category, item.Lane.Name, cause);
    }

    private void DownloadEnded(Lane lane)
    {
        var settled = new List<Settlement>();
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            var failed = lane.Waiting.Values
                .Where(item => item.Download is { IsCompleted: true } download
                    && !(download.IsCompletedSuccessfully && download.Result is PrepareResult.Ready))
                .ToList();
            foreach (var item in failed)
            {
                lane.Waiting.Remove(item.Order);
                Retire(item);
                var download = item.Download!;
                if (download.IsCompletedSuccessfully)
                {
                    settled.Add(NotPrepared(item, download.Result));
                    continue;
                }

                var errorType = download.Exception?.InnerException?.GetType().Name ?? nameof(TaskCanceledException);
                RaiseFault(errorType);
                settled.Add(new Settlement(item.Pending, null, EngineErrorCategory.Unavailable, lane.Name, errorType));
            }

            Pump(lane);
        }

        settled.ForEach(Conclude);
    }

    private void Expire(Item item)
    {
        bool requested;
        lock (gate)
        {
            if (!Retire(item))
            {
                return;
            }

            requested = inFlight.Contains(item);
            item.Lane.Waiting.Remove(item.Order);
        }

        Cancel(item);
        Conclude(new Settlement(
            item.Pending,
            null,
            EngineErrorCategory.Timeout,
            requested ? item.Lane.Name : null,
            MaximumWaitCause));
    }

    private bool RetireLocked(Item item)
    {
        lock (gate)
        {
            return Retire(item);
        }
    }

    private static bool Retire(Item item)
    {
        if (item.Done)
        {
            return false;
        }

        item.Done = true;
        item.Timer?.Dispose();
        return true;
    }

    private void Cancel(Item item)
    {
        try
        {
            item.Cancellation.Cancel();
        }
        catch (AggregateException exception)
        {
            RaiseFault(exception);
        }
    }

    private void Conclude(Settlement settlement)
    {
        if (settlement is { FailedEngine: { } engine, Error: { } error })
        {
            diagnostics?.RecordEngineFailure(engine, error, settlement.Cause);
        }

        var lineId = settlement.Pending.Line.LineId;
        var state = settlement.Text is null ? LineState.Failed : LineState.Translated;
        var applied = lines.Update(lineId, line => line with { State = state, TranslatedText = settlement.Text });
        if (applied != LineUpdateResult.Applied)
        {
            return;
        }

        try
        {
            Completed?.Invoke(new TranslateOutcome(lineId, state, settlement.Error));
        }
        catch (Exception exception)
        {
            RaiseFault(exception);
        }
    }

    private void RaiseDownloadStarted(ModelDownload download)
    {
        try
        {
            DownloadStarted?.Invoke(download);
        }
        catch (Exception exception)
        {
            RaiseFault(exception);
        }
    }

    private void RaiseFault(Exception exception) => RaiseFault(exception.GetType().Name);

    private void RaiseFault(string errorType)
    {
        try
        {
            Faulted?.Invoke(new SessionFault(Component, errorType));
        }
        catch (Exception)
        {
            return;
        }
    }

    private sealed class Lane(string name, IEngine engine, int limit)
    {
        public string Name { get; } = name;

        public IEngine Engine { get; } = engine;

        public int Limit { get; } = limit;

        public int Running { get; set; }

        public SortedDictionary<long, Item> Waiting { get; } = [];
    }

    private sealed class Item(long order, PendingTranslation pending, Lane lane, DateTimeOffset deadline)
    {
        public long Order { get; } = order;

        public PendingTranslation Pending { get; } = pending;

        public Lane Lane { get; } = lane;

        public DateTimeOffset Deadline { get; } = deadline;

        public CancellationTokenSource Cancellation { get; } = new();

        public ITimer? Timer { get; set; }

        public Task<PrepareResult>? Download { get; set; }

        public bool Done { get; set; }
    }

    private sealed record Settlement(
        PendingTranslation Pending,
        string? Text,
        EngineErrorCategory? Error,
        string? FailedEngine = null,
        string? Cause = null);
}
