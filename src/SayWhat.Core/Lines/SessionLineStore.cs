using SayWhat.Core.LogIngest;

namespace SayWhat.Core.Lines;

public sealed class SessionLineStore
{
    public const string Component = "SessionLineStore";

    private readonly object _gate = new();
    private readonly List<Line> _lines = [];
    private readonly Dictionary<LineId, int> _indexById = [];
    private readonly Queue<Action> _deliveries = new();
    private bool _dispatching;

    public event Action<LineChange>? Changed;

    public event Action<SessionFault>? Faulted;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _lines.Count;
            }
        }
    }

    public IReadOnlyList<Line> Snapshot()
    {
        lock (_gate)
        {
            return _lines.ToArray();
        }
    }

    public bool TryGet(LineId lineId, out Line line)
    {
        lock (_gate)
        {
            if (_indexById.TryGetValue(lineId, out var index))
            {
                line = _lines[index];
                return true;
            }
        }

        line = null!;
        return false;
    }

    public bool Add(Line line)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (_gate)
        {
            if (!_indexById.TryAdd(line.LineId, _lines.Count))
            {
                return false;
            }

            _lines.Add(line);
            Raise(new LineChange(LineChangeKind.Added, line));
            return true;
        }
    }

    public LineUpdateResult Update(LineId lineId, Func<Line, Line> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            if (!_indexById.TryGetValue(lineId, out var index))
            {
                return LineUpdateResult.NotFound;
            }

            var current = _lines[index];
            if (current.State == LineState.Failed)
            {
                return LineUpdateResult.DiscardedAfterFailed;
            }

            if (LineStates.IsFinal(current.State))
            {
                return LineUpdateResult.RefusedFinal;
            }

            var updated = change(current);
            if (updated.LineId != lineId || !LineStates.CanTransition(current.State, updated.State))
            {
                return LineUpdateResult.RefusedTransition;
            }

            _lines[index] = updated;
            Raise(new LineChange(LineChangeKind.Updated, updated));
            return LineUpdateResult.Applied;
        }
    }

    public LineUpdateResult Fail(LineId lineId) =>
        Update(lineId, line => line with { State = LineState.Failed });

    public int FailPending()
    {
        lock (_gate)
        {
            var pending = _lines.Where(line => line.State == LineState.Pending).Select(line => line.LineId).ToArray();
            foreach (var lineId in pending)
            {
                Fail(lineId);
            }

            return pending.Length;
        }
    }

    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_dispatching)
            {
                return Task.CompletedTask;
            }

            var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _deliveries.Enqueue(delivered.SetResult);
            return delivered.Task.WaitAsync(cancellationToken);
        }
    }

    private void Raise(LineChange change)
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        _deliveries.Enqueue(() => Deliver(handlers, change));
        if (!_dispatching)
        {
            _dispatching = true;
            _ = Task.Run(Dispatch);
        }
    }

    private void Dispatch()
    {
        while (true)
        {
            Action? delivery;
            lock (_gate)
            {
                if (!_deliveries.TryDequeue(out delivery))
                {
                    _dispatching = false;
                    return;
                }
            }

            delivery();
        }
    }

    private void Deliver(Action<LineChange> handlers, LineChange change)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(change);
            }
            catch (Exception exception)
            {
                RaiseFault(exception);
            }
        }
    }

    private void RaiseFault(Exception exception)
    {
        try
        {
            Faulted?.Invoke(new SessionFault(Component, exception.GetType().Name));
        }
        catch (Exception)
        {
            return;
        }
    }
}
