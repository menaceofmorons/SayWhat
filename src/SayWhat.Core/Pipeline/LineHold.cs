using System.Runtime.CompilerServices;
using SayWhat.Core.Engines;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;

namespace SayWhat.Core.Pipeline;

internal sealed class LineHold
{
    private static readonly ConditionalWeakTable<SessionLineStore, LineHold> Holds = new();

    private readonly SessionLineStore store;
    private readonly object gate = new();
    private readonly HashSet<LanguagePair> downloading = [];
    private Batch? batch;

    private LineHold(SessionLineStore store) => this.store = store;

    public static LineHold For(SessionLineStore store) => Holds.GetValue(store, key => new LineHold(key));

    public bool Add(Line line)
    {
        lock (gate)
        {
            if (batch is null)
            {
                return store.Add(line);
            }

            if (store.TryGet(line.LineId, out _) || !batch.Lines.Add(line))
            {
                return false;
            }

            var current = batch;
            current.Timer ??= current.Clock.CreateTimer(_ => Release(current), null, current.MaximumWait, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    public bool TryGet(LineId lineId, out Line line)
    {
        lock (gate)
        {
            return (batch is not null && batch.Lines.TryGet(lineId, out line)) || store.TryGet(lineId, out line);
        }
    }

    public LineUpdateResult Update(LineId lineId, Func<Line, Line> change)
    {
        lock (gate)
        {
            if (batch is null || !batch.Lines.TryGet(lineId, out _))
            {
                return store.Update(lineId, change);
            }

            var result = batch.Lines.Update(lineId, change);
            ReleaseWhenTranslated();
            return result;
        }
    }

    public void Hold(LanguagePair pair, Task<PrepareResult> download, bool isShort, TimeSpan maximumWait, TimeProvider clock)
    {
        Batch? joined = null;
        lock (gate)
        {
            if (download.IsCompleted || !downloading.Add(pair))
            {
                return;
            }

            if (isShort)
            {
                joined = batch ??= new Batch(maximumWait, clock);
                joined.Awaited++;
            }
        }

        download.ContinueWith(
            ended => Ended(pair, joined, ended.IsCompletedSuccessfully && ended.Result is PrepareResult.Ready),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    public void Release()
    {
        lock (gate)
        {
            ReleaseLocked();
        }
    }

    private void Release(Batch expired)
    {
        lock (gate)
        {
            if (batch == expired)
            {
                ReleaseLocked();
            }
        }
    }

    private void Ended(LanguagePair pair, Batch? joined, bool ready)
    {
        lock (gate)
        {
            downloading.Remove(pair);
            if (joined is null || batch != joined)
            {
                return;
            }

            if (!ready)
            {
                ReleaseLocked();
                return;
            }

            joined.Awaited--;
            ReleaseWhenTranslated();
        }
    }

    private void ReleaseWhenTranslated()
    {
        if (batch is { Awaited: 0 } && batch.Lines.Snapshot().All(line => line.State != LineState.Pending))
        {
            ReleaseLocked();
        }
    }

    private void ReleaseLocked()
    {
        if (batch is null)
        {
            return;
        }

        batch.Timer?.Dispose();
        foreach (var line in batch.Lines.Snapshot())
        {
            store.Add(line);
        }

        batch = null;
    }

    private sealed class Batch(TimeSpan maximumWait, TimeProvider clock)
    {
        public SessionLineStore Lines { get; } = new();

        public TimeSpan MaximumWait { get; } = maximumWait;

        public TimeProvider Clock { get; } = clock;

        public int Awaited { get; set; }

        public ITimer? Timer { get; set; }
    }
}
