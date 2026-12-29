using SayWhat.Core.Diagnostics;

namespace SayWhat.Core.LogIngest;

public sealed record SessionFault(string Component, string ExceptionType);

public sealed class SessionIngest : IDisposable
{
    public const string IngestComponent = "SessionIngest";
    public const string ConsumerComponent = "LineConsumer";
    public const string WarningComponent = "WarningConsumer";

    private const int HeaderReadBytes = 4096;

    private readonly LogWatcher watcher;
    private readonly LiveChannel channel;
    private readonly Action<ParsedLine> onLine;
    private readonly Action<ParseWarning>? onWarning;
    private readonly DiagnosticsLog? diagnostics;
    private readonly object gate = new();
    private readonly LogLineParser parser;
    private int started;
    private int ended;
    private int disposed;

    public SessionIngest(
        LogWatcher watcher,
        LiveChannel channel,
        Action<ParsedLine> onLine,
        Action<ParseWarning>? onWarning = null,
        DiagnosticsLog? diagnostics = null)
    {
        this.watcher = watcher;
        this.channel = channel;
        this.onLine = onLine;
        this.onWarning = onWarning;
        this.diagnostics = diagnostics;
        parser = new LogLineParser(fileName: Path.GetFileName(channel.FilePath));
    }

    public event Action<SessionFault>? Faulted;

    public event Action? SessionEnded;

    public LogHeader? Header => parser.Header;

    public int TailLineNumber { get; private set; }

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) == 1)
        {
            return;
        }

        try
        {
            watcher.Follow(channel, BeginAt);
        }
        catch (Exception ex)
        {
            watcher.LinesAvailable -= OnLines;
            watcher.SessionEnded -= OnSessionEnded;
            ReportStartFailure(ex);
            RaiseFault(IngestComponent, ex);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        watcher.LinesAvailable -= OnLines;
        watcher.SessionEnded -= OnSessionEnded;
        watcher.Stop();
    }

    private void BeginAt(long tailPosition)
    {
        using var stream = new FileStream(channel.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var head = new byte[(int)Math.Min(HeaderReadBytes, tailPosition)];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var encoding = LogTextDecoder.DetectEncoding(head.AsSpan(0, read));

        ParseHeader(LogTextDecoder.ReadCompleteLines(head[..read], encoding.PreambleLength, encoding).Lines);
        TailLineNumber = LogTextDecoder.CountNewlines(stream, tailPosition, encoding) + 1;
        lock (gate)
        {
            parser.ResumeAt(TailLineNumber);
        }

        watcher.LinesAvailable += OnLines;
        watcher.SessionEnded += OnSessionEnded;
    }

    private void ParseHeader(IReadOnlyList<DecodedLine> lines)
    {
        IReadOnlyList<ParseWarning> warnings = [];
        lock (gate)
        {
            foreach (var line in lines)
            {
                warnings = parser.Parse([line]).Warnings;
                if (warnings.Count > 0 || parser.Header is not null)
                {
                    break;
                }
            }
        }

        Report(warnings);
    }

    private void Report(IReadOnlyList<ParseWarning> warnings)
    {
        foreach (var warning in warnings)
        {
            Record(warning);
            Deliver(WarningComponent, () => onWarning?.Invoke(warning));
        }
    }

    private void Record(ParseWarning warning)
    {
        if (warning.Kind == ParseWarningKind.LineUnparseable)
        {
            diagnostics?.RecordUnreadableLine(warning.FileName, warning.LineNumber!.Value, warning.RawText!);
        }
        else
        {
            diagnostics?.RecordError(
                IngestComponent,
                nameof(ParseWarningKind.HeaderUnreadable),
                fileName: warning.FileName,
                lineNumber: warning.LineNumber);
        }
    }

    private void ReportStartFailure(Exception exception)
    {
        var fileName = Path.GetFileName(channel.FilePath);
        diagnostics?.RecordError(IngestComponent, exception.GetType().Name, fileName: fileName);
        if (exception is IOException or UnauthorizedAccessException)
        {
            var warning = new ParseWarning(null, ParseWarningKind.HeaderUnreadable, fileName, null, null);
            Deliver(WarningComponent, () => onWarning?.Invoke(warning));
        }
    }

    private void OnLines(IReadOnlyList<DecodedLine> decoded)
    {
        try
        {
            ParseResult result;
            lock (gate)
            {
                result = parser.Parse(decoded);
            }

            Report(result.Warnings);

            foreach (var line in result.Lines)
            {
                Deliver(ConsumerComponent, () => onLine(line));
            }
        }
        catch (Exception ex)
        {
            RaiseFault(IngestComponent, ex);
        }
    }

    private void OnSessionEnded()
    {
        if (Interlocked.Exchange(ref ended, 1) == 1)
        {
            return;
        }

        try
        {
            SessionEnded?.Invoke();
        }
        catch (Exception ex)
        {
            RaiseFault(IngestComponent, ex);
        }
    }

    private void Deliver(string component, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            RaiseFault(component, ex);
        }
    }

    private void RaiseFault(string component, Exception exception)
    {
        try
        {
            Faulted?.Invoke(new SessionFault(component, exception.GetType().Name));
        }
        catch (Exception)
        {
        }
    }
}
