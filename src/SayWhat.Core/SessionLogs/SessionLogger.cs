using System.Text;
using System.Threading.Channels;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;

namespace SayWhat.Core.SessionLogs;

public sealed class SessionLogger : IAsyncDisposable
{
    public const string Component = "SessionLogger";

    // TUNE: `session-log.rewrite.interval`, groups a burst of back-fills into one rewrite.
    public static readonly TimeSpan RewriteInterval = TimeSpan.FromSeconds(1);

    // TUNE: closing-write retries, together outlast a brief lock by antivirus, a sync client or a reader.
    internal const int CloseRetries = 5;

    internal static readonly TimeSpan CloseRetryDelay = TimeSpan.FromMilliseconds(200);

    private const string TemporaryExtension = ".tmp";

    private static readonly Encoding FileEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    private readonly SessionLineStore _store;
    private readonly DiagnosticsLog? _diagnostics;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _rewriteInterval;
    private readonly IReadOnlyList<string> _header;
    private readonly Channel<LineChange> _changes =
        Channel.CreateUnbounded<LineChange>(new UnboundedChannelOptions { SingleReader = true });
    private readonly List<Line> _lines = [];
    private readonly Dictionary<LineId, int> _indexById = [];
    private readonly Task _writer;
    private readonly object _gate = new();
    private Task? _closing;
    private bool _fileIncomplete;
    private long? _lastRewrite;
    private long? _rewriteRequested;
    private TimeSpan _rewriteDelay;

    public SessionLogger(
        SessionLineStore store,
        SessionLogInfo info,
        DiagnosticsLog? diagnostics = null,
        TimeProvider? clock = null,
        TimeSpan? rewriteInterval = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(info);
        _store = store;
        _diagnostics = diagnostics;
        _clock = clock ?? TimeProvider.System;
        _rewriteInterval = rewriteInterval ?? RewriteInterval;
        var start = _clock.GetUtcNow();
        var path = Path.Combine(info.Folder, SessionLogLayout.FileName(info.EveLogFilePath, start));
        while (File.Exists(path))
        {
            start = start.AddSeconds(1);
            path = Path.Combine(info.Folder, SessionLogLayout.FileName(info.EveLogFilePath, start));
        }

        FilePath = path;
        _header = SessionLogLayout.Header(info, start);
        _store.Changed += OnChanged;
        _writer = Task.Run(WriteAsync);
    }

    public string FilePath { get; }

    internal int Rewrites { get; private set; }

    public Task CloseAsync()
    {
        lock (_gate)
        {
            return _closing ??= CloseOnceAsync();
        }
    }

    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task CloseOnceAsync()
    {
        await _store.FlushAsync().ConfigureAwait(false);
        _store.Changed -= OnChanged;
        _changes.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }

    private void OnChanged(LineChange change) => _changes.Writer.TryWrite(change);

    private async Task WriteAsync()
    {
        TryWriteWhole(closing: false);
        Task<bool>? next = null;
        while (true)
        {
            next ??= _changes.Reader.WaitToReadAsync().AsTask();
            if (_rewriteRequested is { } requested)
            {
                var wait = _rewriteDelay - _clock.GetElapsedTime(requested);
                if (wait > TimeSpan.Zero)
                {
                    using var cancellation = new CancellationTokenSource();
                    await Task.WhenAny(next, Task.Delay(wait, _clock, cancellation.Token)).ConfigureAwait(false);
                    await cancellation.CancelAsync().ConfigureAwait(false);
                }

                if (_clock.GetElapsedTime(requested) >= _rewriteDelay)
                {
                    Rewrite();
                }

                if (!next.IsCompleted)
                {
                    continue;
                }
            }

            if (!await next.ConfigureAwait(false))
            {
                break;
            }

            next = null;
            Apply();
        }

        await WriteClosingAsync().ConfigureAwait(false);
    }

    private async Task WriteClosingAsync()
    {
        for (var retry = 0; !TryWriteWhole(closing: true) && retry < CloseRetries; retry++)
        {
            await Task.Delay(CloseRetryDelay, _clock).ConfigureAwait(false);
        }
    }

    private void Apply()
    {
        var added = new List<Line>();
        var updated = false;
        while (_changes.Reader.TryRead(out var change))
        {
            var line = change.Line;
            if (change.Kind == LineChangeKind.Added)
            {
                _indexById[line.LineId] = _lines.Count;
                _lines.Add(line);
                added.Add(line);
            }
            else if (_indexById.TryGetValue(line.LineId, out var index))
            {
                _lines[index] = line;
                updated = true;
            }
        }

        if (_fileIncomplete)
        {
            RequestRewrite(RemainingInterval());
            return;
        }

        if (added.Count > 0 && !TryAppend(added))
        {
            return;
        }

        if (updated)
        {
            RequestRewrite(_rewriteInterval);
        }
    }

    private TimeSpan RemainingInterval() =>
        _lastRewrite is { } last ? _rewriteInterval - _clock.GetElapsedTime(last) : TimeSpan.Zero;

    private void RequestRewrite(TimeSpan delay)
    {
        if (_rewriteRequested is null)
        {
            _rewriteRequested = _clock.GetTimestamp();
            _rewriteDelay = delay;
        }
    }

    private void Rewrite()
    {
        _rewriteRequested = null;
        _lastRewrite = _clock.GetTimestamp();
        if (TryWriteWhole(closing: false))
        {
            Rewrites++;
        }
    }

    private bool TryAppend(List<Line> added)
    {
        try
        {
            File.AppendAllLines(FilePath, added.Select(SessionLogLayout.Format), FileEncoding);
            return true;
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
            return false;
        }
    }

    private bool TryWriteWhole(bool closing)
    {
        var temporary = FilePath + TemporaryExtension;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllLines(temporary, _header.Concat(Body(closing)), FileEncoding);
            File.Move(temporary, FilePath, overwrite: true);
            _fileIncomplete = false;
            return true;
        }
        catch (Exception exception)
        {
            RecordFailure(exception);
            TryDelete(temporary);
            return false;
        }
    }

    private IEnumerable<string> Body(bool closing)
    {
        var previous = DateTimeOffset.MinValue;
        return _lines
            .Select(line => (Line: line, Time: previous = line.TimestampUtc ?? previous))
            .OrderBy(entry => entry.Time)
            .Select(entry => SessionLogLayout.Format(
                closing && entry.Line.State == LineState.Pending
                    ? entry.Line with { State = LineState.Failed }
                    : entry.Line));
    }

    private void RecordFailure(Exception exception)
    {
        _fileIncomplete = true;
        _diagnostics?.RecordError(Component, exception.GetType().Name, fileName: Path.GetFileName(FilePath));
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception)
        {
            _diagnostics?.RecordError(Component, exception.GetType().Name, fileName: Path.GetFileName(path));
        }
    }
}
