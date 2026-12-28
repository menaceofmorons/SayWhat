using System.Globalization;
using System.Text.RegularExpressions;
using SayWhat.Core.Engines;

namespace SayWhat.Core.Diagnostics;

public sealed partial class DiagnosticsLog
{
    public const string Redaction = "[redacted]";

    private const string FilePrefix = "SayWhat_Diagnostics_";
    private const string FileExtension = ".txt";
    private const string TemporaryExtension = ".tmp";
    private const string FileTimeFormat = "yyyyMMdd_HHmmss";
    private const string EntryTimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    private static readonly TimeSpan CollapseWindow = TimeSpan.FromMinutes(1);

    private readonly string logFolder;
    private readonly TimeSpan cleanUpAge;
    private readonly TimeProvider clock;
    private readonly object gate = new();
    private readonly List<string> entries = [];
    private readonly Dictionary<string, RepeatedEntry> engineFailures = new(StringComparer.Ordinal);

    public DiagnosticsLog(string logFolder, TimeSpan cleanUpAge, TimeProvider? clock = null)
    {
        this.logFolder = logFolder;
        this.cleanUpAge = cleanUpAge;
        this.clock = clock ?? TimeProvider.System;
        var launch = this.clock.GetUtcNow().UtcDateTime.ToString(FileTimeFormat, CultureInfo.InvariantCulture);
        FilePath = Path.Combine(logFolder, FilePrefix + launch + FileExtension);
        Save();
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
        var place = $"Unreadable line, {Path.GetFileName(fileName)} line {lineNumber}";
        var speakerEnd = rawLine.IndexOf('>');
        var body = speakerEnd < 0
            ? $"{place}, length {rawLine.Length}"
            : $"{place}: {rawLine[(speakerEnd + 1)..].Trim()}";

        lock (gate)
        {
            Append(Sanitise(body));
        }

        RaiseUnreadableLinesRecorded();
    }

    public void RecordEngineFailure(string engineName, EngineErrorCategory category, string? cause = null)
    {
        var body = Sanitise($"Engine {engineName}: {category}{Suffix(cause)}");

        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (engineFailures.TryGetValue(body, out var repeated) && now - repeated.FirstSeen < CollapseWindow)
            {
                repeated.Count++;
                entries[repeated.Index] = $"{Stamp(repeated.FirstSeen)} {body} (count {repeated.Count})";
                Save();
                return;
            }

            engineFailures[body] = new RepeatedEntry(entries.Count, now);
            Append(body);
        }
    }

    public void RecordError(
        string component,
        string errorType,
        string? cause = null,
        string? fileName = null,
        int? lineNumber = null)
    {
        var file = fileName is null ? string.Empty : $", {Path.GetFileName(fileName)}";
        var line = lineNumber is null ? string.Empty : $" line {lineNumber}";
        var body = Sanitise($"{component}: {errorType}{file}{line}{Suffix(cause)}");

        lock (gate)
        {
            Append(body);
        }
    }

    private static string Suffix(string? cause) => string.IsNullOrWhiteSpace(cause) ? string.Empty : $": {cause}";

    private static string Sanitise(string body) =>
        KeyCandidate().Replace(
            LineBreaks().Replace(body, " "),
            match => match.Value.Any(char.IsLetter) && match.Value.Any(char.IsDigit) ? Redaction : match.Value);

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
        entries.Add($"{Stamp(clock.GetUtcNow())} {body}");
        Save();
    }

    private void Save()
    {
        var temporary = FilePath + TemporaryExtension;
        try
        {
            Directory.CreateDirectory(logFolder);
            File.WriteAllLines(temporary, entries);
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch (Exception)
        {
            TryDelete(temporary);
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

    [GeneratedRegex(@"[\p{L}\p{Nd}-]{20,}")]
    private static partial Regex KeyCandidate();

    [GeneratedRegex(@"[\r\n\u0085\u2028\u2029]+")]
    private static partial Regex LineBreaks();

    private sealed class RepeatedEntry(int index, DateTimeOffset firstSeen)
    {
        public int Index { get; } = index;

        public DateTimeOffset FirstSeen { get; } = firstSeen;

        public int Count { get; set; } = 1;
    }
}
