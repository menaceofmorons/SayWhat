using System.Text.RegularExpressions;
using SayWhat.Core.Diagnostics;

namespace SayWhat.Core.LogIngest;

public sealed record LiveChannel(
    string Listener,
    string ChannelId,
    string ChannelName,
    string FilePath,
    string LocalLogPath,
    DateTimeOffset? SessionStartUtc);

public sealed record LivePilot(string Listener, IReadOnlyList<LiveChannel> Channels);

public sealed record LogWatcherOptions(
    string SayWhatLogPrefix = LogWatcher.DefaultSayWhatLogPrefix,
    TimeSpan? PollInterval = null,
    bool UseFileNotifications = true);

public sealed partial class LogWatcher : IDisposable
{
    public const string DefaultSayWhatLogPrefix = "SayWhat_";

    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    private const string LocalChannelIdPrefix = "local";
    private const int HeaderReadBytes = 4096;

    private readonly IEveLogFolder folder;
    private readonly ILogLockProbe probe;
    private readonly LogWatcherOptions options;
    private readonly DiagnosticsLog? diagnostics;
    private readonly object gate = new();
    private Tail? tail;

    public LogWatcher(
        IEveLogFolder folder,
        ILogLockProbe probe,
        LogWatcherOptions? options = null,
        DiagnosticsLog? diagnostics = null)
    {
        this.diagnostics = diagnostics;
        this.folder = folder;
        this.probe = probe;
        this.options = options ?? new LogWatcherOptions();
    }

    public event Action<IReadOnlyList<DecodedLine>>? LinesAvailable;

    public event Action? SessionEnded;

    public IReadOnlyList<LivePilot> ListLivePilots()
    {
        var pilots = new List<LivePilot>();

        foreach (var files in LogFilesByCharacter())
        {
            var (entries, local) = ReadCurrentSession(files);
            if (local is null || probe.Probe(local.Path) != LogLockState.Held)
            {
                continue;
            }

            var channels = entries
                .DistinctBy(e => e.Header.ChannelId, StringComparer.OrdinalIgnoreCase)
                .OrderBy(e => e.Header.ChannelName, StringComparer.OrdinalIgnoreCase)
                .Select(e => new LiveChannel(
                    e.Header.Listener,
                    e.Header.ChannelId,
                    e.Header.ChannelName,
                    e.Path,
                    local.Path,
                    e.Header.SessionStartUtc))
                .ToList();

            pilots.Add(new LivePilot(local.Header.Listener, channels));
        }

        return pilots.OrderBy(p => p.Listener, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public void Follow(LiveChannel channel, Action<long>? beforeFirstRead = null)
    {
        Stop();
        var started = new Tail(channel, probe, options, OnLines, OnSessionEnded);
        try
        {
            started.Start(beforeFirstRead);
        }
        catch
        {
            started.Dispose();
            throw;
        }

        lock (gate)
        {
            tail = started;
        }
    }

    public void Stop()
    {
        Tail? current;
        lock (gate)
        {
            current = tail;
            tail = null;
        }

        current?.Dispose();
    }

    public void Dispose() => Stop();

    private void OnLines(IReadOnlyList<DecodedLine> lines)
    {
        foreach (var subscriber in LinesAvailable?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action<IReadOnlyList<DecodedLine>>)subscriber)(lines);
            }
            catch (Exception)
            {
            }
        }
    }

    private void OnSessionEnded()
    {
        foreach (var subscriber in SessionEnded?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)subscriber)();
            }
            catch (Exception)
            {
            }
        }
    }

    private static bool IsLocal(LogHeader header) =>
        header.ChannelId.StartsWith(LocalChannelIdPrefix, StringComparison.OrdinalIgnoreCase);

    private List<List<LogFile>> LogFilesByCharacter()
    {
        var byCharacter = new Dictionary<string, List<LogFile>>(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(folder.Path))
            {
                return [];
            }

            foreach (var path in Directory.EnumerateFiles(folder.Path, "*.txt"))
            {
                var match = FileNamePattern().Match(Path.GetFileName(path));
                if (!match.Success || IsSayWhatFile(path))
                {
                    continue;
                }

                var character = match.Groups["id"].Value;
                if (!byCharacter.TryGetValue(character, out var files))
                {
                    byCharacter[character] = files = [];
                }

                files.Add(new LogFile(path, match.Groups["stamp"].Value));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            diagnostics?.RecordError(nameof(LogWatcher), ex.GetType().Name);
            return [];
        }

        return [.. byCharacter.Values];
    }

    private (List<Entry> Entries, Entry? Local) ReadCurrentSession(List<LogFile> files)
    {
        var entries = new List<Entry>();
        Entry? local = null;
        var localStamp = string.Empty;

        foreach (var file in files.OrderByDescending(f => f.Stamp, StringComparer.Ordinal))
        {
            if (local is not null && string.CompareOrdinal(file.Stamp, localStamp) < 0)
            {
                break;
            }

            var header = TryReadHeader(file.Path);
            if (header is null)
            {
                continue;
            }

            var entry = new Entry(file.Path, header);
            entries.Add(entry);
            if (local is null && IsLocal(header))
            {
                local = entry;
                localStamp = file.Stamp;
            }
        }

        return (entries, local);
    }

    [GeneratedRegex(@"^.+_(?<stamp>\d{8}_\d{6})_(?<id>\d+)\.txt$")]
    private static partial Regex FileNamePattern();

    private bool IsSayWhatFile(string path) =>
        options.SayWhatLogPrefix.Length > 0
        && Path.GetFileName(path).StartsWith(options.SayWhatLogPrefix, StringComparison.OrdinalIgnoreCase);

    private LogHeader? TryReadHeader(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[HeaderReadBytes];
            var read = stream.Read(buffer, 0, buffer.Length);
            var bytes = buffer[..read];
            var encoding = LogTextDecoder.DetectEncoding(bytes);
            var chunk = LogTextDecoder.ReadCompleteLines(bytes, encoding.PreambleLength, encoding);
            var parser = new LogLineParser(fileName: Path.GetFileName(path));
            var warnings = parser.Parse(chunk.Lines).Warnings;
            if (parser.Header is null && (warnings.Count > 0 || read == HeaderReadBytes))
            {
                RecordUnreadableFile(path, nameof(ParseWarningKind.HeaderUnreadable));
            }

            return parser.Header;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordUnreadableFile(path, ex.GetType().Name);
            return null;
        }
    }

    private void RecordUnreadableFile(string path, string errorType) =>
        diagnostics?.RecordError(nameof(LogWatcher), errorType, fileName: path);

    private sealed record LogFile(string Path, string Stamp);

    private sealed record Entry(string Path, LogHeader Header);

    private sealed class Tail : IDisposable
    {
        private readonly LiveChannel channel;
        private readonly ILogLockProbe probe;
        private readonly LogWatcherOptions options;
        private readonly Action<IReadOnlyList<DecodedLine>> onLines;
        private readonly Action onSessionEnded;
        private readonly CancellationTokenSource cancel = new();
        private readonly SemaphoreSlim wake = new(0, 1);
        private FileStream? stream;
        private FileSystemWatcher? watcher;
        private LogEncoding? encoding;
        private long position;
        private Task? loop;
        private int callbackThreadId;
        private int disposed;
        private int released;

        public Tail(
            LiveChannel channel,
            ILogLockProbe probe,
            LogWatcherOptions options,
            Action<IReadOnlyList<DecodedLine>> onLines,
            Action onSessionEnded)
        {
            this.channel = channel;
            this.probe = probe;
            this.options = options;
            this.onLines = onLines;
            this.onSessionEnded = onSessionEnded;
        }

        public void Start(Action<long>? beforeFirstRead)
        {
            try
            {
                stream = new FileStream(channel.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var head = new byte[3];
                var headRead = stream.Read(head, 0, head.Length);
                encoding = LogTextDecoder.DetectEncoding(head.AsSpan(0, headRead));
                position = LastLineBoundary(stream.Length);

                if (options.UseFileNotifications)
                {
                    StartWatcher();
                }

                beforeFirstRead?.Invoke(position);
                loop = Task.Run(RunAsync);
            }
            catch
            {
                ReleaseResources();
                throw;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1)
            {
                return;
            }

            cancel.Cancel();
            if (callbackThreadId == Environment.CurrentManagedThreadId)
            {
                return;
            }

            try
            {
                loop?.Wait();
            }
            catch (AggregateException)
            {
            }

            ReleaseResources();
            cancel.Dispose();
            wake.Dispose();
        }

        private void ReleaseResources()
        {
            if (Interlocked.Exchange(ref released, 1) == 1)
            {
                return;
            }

            watcher?.Dispose();
            stream?.Dispose();
        }

        private long LastLineBoundary(long length)
        {
            const int chunkBytes = 4096;
            var unit = encoding!.UnitSize;
            var floor = (long)encoding.PreambleLength;
            if (length <= floor)
            {
                return length;
            }

            var end = length - ((length - floor) % unit);
            var buffer = new byte[chunkBytes];
            while (end > floor)
            {
                var start = Math.Max(floor, end - chunkBytes);
                var count = (int)(end - start);
                stream!.Position = start;
                stream.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
                for (var i = count - unit; i >= 0; i -= unit)
                {
                    if (IsNewlineUnit(buffer, i))
                    {
                        return start + i + unit;
                    }
                }

                end = start;
            }

            return floor;
        }

        private bool IsNewlineUnit(byte[] bytes, int index)
        {
            if (encoding!.UnitSize == 1)
            {
                return bytes[index] == 0x0A;
            }

            return encoding.BigEndian
                ? bytes[index] == 0x00 && bytes[index + 1] == 0x0A
                : bytes[index] == 0x0A && bytes[index + 1] == 0x00;
        }

        private void StartWatcher()
        {
            var directory = Path.GetDirectoryName(channel.FilePath)!;
            watcher = new FileSystemWatcher(directory, Path.GetFileName(channel.FilePath))
            {
                NotifyFilter = NotifyFilters.Size | NotifyFilters.LastWrite,
            };
            watcher.Changed += (_, _) => Signal();
            watcher.EnableRaisingEvents = true;
        }

        private void Signal()
        {
            try
            {
                wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private async Task RunAsync()
        {
            var interval = options.PollInterval ?? DefaultPollInterval;
            try
            {
                while (!cancel.IsCancellationRequested)
                {
                    await wake.WaitAsync(interval, cancel.Token).ConfigureAwait(false);
                    ReadNewLines();

                    if (!cancel.IsCancellationRequested && probe.Probe(channel.LocalLogPath) == LogLockState.NotHeld)
                    {
                        Notify(onSessionEnded);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                ReleaseResources();
            }
        }

        private void Notify(Action callback)
        {
            callbackThreadId = Environment.CurrentManagedThreadId;
            try
            {
                callback();
            }
            finally
            {
                callbackThreadId = 0;
            }
        }

        private void ReadNewLines()
        {
            DecodedChunk chunk;
            try
            {
                var length = stream!.Length;
                if (length <= position)
                {
                    return;
                }

                var buffer = new byte[length - position];
                stream.Position = position;
                var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                chunk = LogTextDecoder.ReadCompleteLines(buffer[..read], 0, encoding!);
            }
            catch (IOException)
            {
                return;
            }

            if (chunk.Lines.Count == 0 || cancel.IsCancellationRequested)
            {
                return;
            }

            var lines = chunk.Lines.Select(l => l with { ByteOffset = l.ByteOffset + position }).ToList();
            position += chunk.NextOffset;
            Notify(() => onLines(lines));
        }
    }
}
