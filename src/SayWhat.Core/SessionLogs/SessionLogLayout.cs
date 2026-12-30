using System.Globalization;
using System.Text.RegularExpressions;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;

namespace SayWhat.Core.SessionLogs;

public static partial class SessionLogLayout
{
    private const string FileExtension = ".txt";
    private const string FileTimeFormat = "yyyyMMdd_HHmmss";
    private const string HeaderTimeFormat = "yyyy.MM.dd HH:mm:ss";

    public static string FileName(string eveLogFilePath, DateTimeOffset startUtc)
    {
        var match = EveFileName().Match(Path.GetFileName(eveLogFilePath));
        if (!match.Success)
        {
            throw new ArgumentException("Not an EVE chat log file name.", nameof(eveLogFilePath));
        }

        var start = startUtc.UtcDateTime.ToString(FileTimeFormat, CultureInfo.InvariantCulture);
        return $"{LogWatcher.DefaultSayWhatLogPrefix}{match.Groups["channel"].Value}_{start}_{match.Groups["id"].Value}{FileExtension}";
    }

    public static IReadOnlyList<string> Header(SessionLogInfo info, DateTimeOffset startUtc)
    {
        ArgumentNullException.ThrowIfNull(info);
        return
        [
            "SayWhat session log",
            $"Channel: {OneLine(info.ChannelName)}",
            $"Pilot: {OneLine(info.Pilot)}",
            $"Session start: {startUtc.UtcDateTime.ToString(HeaderTimeFormat, CultureInfo.InvariantCulture)} UTC",
            $"SayWhat version: {OneLine(info.SayWhatVersion)}",
            $"Target language: {OneLine(info.TargetLanguage)}",
            string.Empty,
        ];
    }

    public static string Format(Line line)
    {
        var parts = LineLayout.Parts(line);
        var time = parts.Timestamp is null ? null : $"[{parts.Timestamp[(parts.Timestamp.LastIndexOf(' ') + 1)..]}]";
        var speaker = parts.Speaker is null ? null : $"{parts.Speaker} >";
        string?[] segments = [time, speaker, parts.Badge, parts.Marker, parts.Text];
        return OneLine(string.Join(' ', segments.Where(segment => !string.IsNullOrEmpty(segment))));
    }

    private static string OneLine(string text) => LineBreaks().Replace(text, " ");

    [GeneratedRegex(@"^(?<channel>.+)_\d{8}_\d{6}_(?<id>\d+)\.txt$")]
    private static partial Regex EveFileName();

    [GeneratedRegex(@"[\r\n\u0085\u2028\u2029]+")]
    private static partial Regex LineBreaks();
}
