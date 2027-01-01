using System.Globalization;
using System.Text.RegularExpressions;
using SayWhat.Core.Engines;

namespace SayWhat.Core.Diagnostics;

public sealed partial class DiagnosticsLog
{
    public const string Redaction = "[redacted]";
    public const int MaximumEntries = 5000;

    private const string ProfileVariable = "%USERPROFILE%";
    private const int KeyLength = 20;
    private const string FilePrefix = "SayWhat_Diagnostics_";
    private const string FileExtension = ".txt";
    private const string TemporaryExtension = ".tmp";
    private const string FileTimeFormat = "yyyyMMdd_HHmmss";
    private const string EntryTimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private static readonly TimeSpan CollapseWindow = TimeSpan.FromMinutes(1);
    private static readonly Regex? ProfilePath =
        ProfilePattern(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    // TUNE: groups a burst of entries into one rewrite without a visible delay in the file.
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(500);

    private readonly string logFolder;
    private readonly TimeSpan cleanUpAge;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private readonly object writeGate = new();
    private readonly Queue<Entry> entries = new();
    private readonly Dictionary<string, Entry> latest = new(StringComparer.Ordinal);
    private readonly ITimer writer;
    private int droppedCount;
    private DateTimeOffset lastDropped;
    private bool unwritten = true;
    private bool writeScheduled;

    public DiagnosticsLog(string logFolder, TimeSpan cleanUpAge, TimeProvider? clock = null)
    {
        this.logFolder = logFolder;
        this.cleanUpAge = cleanUpAge;
        this.clock = clock ?? TimeProvider.System;
        var launch = this.clock.GetUtcNow().UtcDateTime.ToString(FileTimeFormat, CultureInfo.InvariantCulture);
        FilePath = Path.Combine(logFolder, FilePrefix + launch + FileExtension);
        writer = this.clock.CreateTimer(_ => WriteScheduled(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Flush();
    }

    public event Action? UnreadableLinesRecorded;

    public string FilePath { get; }

    public void DeleteExpiredFiles()
    {
        try
        {
            var oldestKept = clock.GetUtcNow().UtcDateTime - cleanUpAge;
            foreach (var path in Directory.EnumerateFiles(logFolder, FilePrefix + "*"))
            {
                if (LaunchTimeOf(path) < oldestKept)
                {
                    TryDelete(path);
                }
            }
        }
        catch (Exception)
        {
        }
    }

    public void RecordUnreadableLine(string fileName, int lineNumber, string rawLine)
    {
        var place = $"Unreadable line, {Name(Path.GetFileName(fileName))} line {lineNumber}";
        var speakerEnd = rawLine.IndexOf('>');
        var body = speakerEnd < 0
            ? $"{place}, length {rawLine.Length}"
            : $"{place}: {FreeText(rawLine[(speakerEnd + 1)..].Trim())}";

        Append(body);
        RaiseUnreadableLinesRecorded();
    }

    public void RecordEngineFailure(string engineName, EngineErrorCategory category, string? cause = null) =>
        Append($"Engine {Name(engineName)}: {category}{Suffix(cause)}");

    public void RecordError(
        string component,
        string errorType,
        string? cause = null,
        string? fileName = null,
        int? lineNumber = null)
    {
        var file = fileName is null ? string.Empty : $", {Name(Path.GetFileName(fileName))}";
        var line = lineNumber is null ? string.Empty : $" line {lineNumber}";
        Append($"{Name(component)}: {Name(errorType)}{file}{line}{Suffix(cause)}");
    }

    public void Flush()
    {
        lock (writeGate)
        {
            string[] lines;
            lock (gate)
            {
                if (!unwritten)
                {
                    return;
                }

                lines = Lines();
                unwritten = false;
            }

            if (!TryWrite(lines))
            {
                lock (gate)
                {
                    unwritten = true;
                }
            }
        }
    }

    private static string Suffix(string? cause) =>
        string.IsNullOrWhiteSpace(cause) ? string.Empty : $": {FreeText(cause)}";

    private static string FreeText(string text) => KeyInText().Replace(HideProfile(text), Redact);

    private static string Name(string name) => KeyInName().Replace(HideProfile(name), Redact);

    private static string HideProfile(string text) => ProfilePath?.Replace(text, ProfileVariable) ?? text;

    private static Regex? ProfilePattern(string profile)
    {
        var folder = profile.TrimEnd('\\', '/');
        if (folder.Length == 0)
        {
            return null;
        }

        var path = string.Join(@"[\\/]+", folder.Split('\\', '/').Select(Regex.Escape));
        const string LongerName = @"[\p{L}\p{M}\p{N}_\-~$&#@]|\.+[\p{L}\p{N}_]| +[^\\/:""'<>|*?\r\n]*[\\/]";
        return new Regex($"{path}(?!{LongerName})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string Redact(Match match) =>
        match.Length >= KeyLength && match.Value.Any(char.IsLetter) && match.Value.Any(char.IsDigit)
            ? Redaction
            : match.Value;

    private static string Stamp(DateTimeOffset time) =>
        time.UtcDateTime.ToString(EntryTimeFormat, CultureInfo.InvariantCulture);

    private static DateTime? LaunchTimeOf(string path)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(TemporaryExtension, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^TemporaryExtension.Length];
        }

        if (!name.EndsWith(FileExtension, StringComparison.OrdinalIgnoreCase)
            || name.Length != FilePrefix.Length + FileTimeFormat.Length + FileExtension.Length)
        {
            return null;
        }

        return DateTime.TryParseExact(
            name.AsSpan(FilePrefix.Length, FileTimeFormat.Length),
            FileTimeFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var launch)
            ? launch
            : null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
        }
    }

    private void Append(string body)
    {
        var line = LineBreaks().Replace(body, " ");

        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (latest.TryGetValue(line, out var repeated) && now - repeated.FirstSeen < CollapseWindow)
            {
                repeated.Count++;
            }
            else
            {
                if (entries.Count == MaximumEntries)
                {
                    DropOldest(now);
                }

                var entry = new Entry(line, now);
                entries.Enqueue(entry);
                latest[line] = entry;
            }

            unwritten = true;
            if (!writeScheduled)
            {
                writeScheduled = true;
                writer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void DropOldest(DateTimeOffset now)
    {
        var oldest = entries.Dequeue();
        if (latest.TryGetValue(oldest.Body, out var current) && current == oldest)
        {
            latest.Remove(oldest.Body);
        }

        droppedCount++;
        lastDropped = now;
    }

    private string[] Lines()
    {
        var lines = entries.Select(entry =>
            entry.Count == 1
                ? $"{Stamp(entry.FirstSeen)} {entry.Body}"
                : $"{Stamp(entry.FirstSeen)} {entry.Body} (count {entry.Count})");

        return droppedCount == 0
            ? [.. lines]
            : [$"{Stamp(lastDropped)} {droppedCount} earlier entries dropped", .. lines];
    }

    private void WriteScheduled()
    {
        lock (gate)
        {
            writeScheduled = false;
        }

        Flush();
    }

    private bool TryWrite(string[] lines)
    {
        var temporary = FilePath + TemporaryExtension;
        try
        {
            Directory.CreateDirectory(logFolder);
            File.WriteAllLines(temporary, lines);
            File.Move(temporary, FilePath, overwrite: true);
            return true;
        }
        catch (Exception)
        {
            TryDelete(temporary);
            return false;
        }
    }

    private void RaiseUnreadableLinesRecorded()
    {
        try
        {
            UnreadableLinesRecorded?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}_-]+(?:\.+[\p{L}\p{Nd}_-]+)*")]
    private static partial Regex KeyInText();

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex KeyInName();

    [GeneratedRegex(@"[\r\n\u0085\u2028\u2029]+")]
    private static partial Regex LineBreaks();

    private sealed class Entry(string body, DateTimeOffset firstSeen)
    {
        public string Body { get; } = body;

        public DateTimeOffset FirstSeen { get; } = firstSeen;

        public int Count { get; set; } = 1;
    }
}
