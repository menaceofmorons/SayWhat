using System.ComponentModel;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.SessionLogs;

namespace SayWhat.App.Channel;

public enum LineInk
{
    Plain,
    Dim,
    Alert,
}

public sealed record LineRun(string Text, LineInk Ink);

public sealed class ChannelLineItem(Line line) : INotifyPropertyChanged
{
    private Line line = line;
    private IReadOnlyList<LineRun>? segments;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Line Line
    {
        get => line;
        set
        {
            line = value;
            segments = null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Segments)));
        }
    }

    public IReadOnlyList<LineRun> Segments => segments ??= Split(line);

    public string DisplayText => SessionLogLayout.Format(line);

    public override string ToString() => DisplayText;

    private static IReadOnlyList<LineRun> Split(Line line)
    {
        var full = SessionLogLayout.Format(line);
        if (line.Kind == LineKind.SystemMessage)
        {
            return [new LineRun(full, LineInk.Alert)];
        }

        var badge = LineLayout.Badge(line);
        var marker = LineLayout.Marker(line.State);
        if (badge is null && marker is null)
        {
            return [new LineRun(full, LineInk.Plain)];
        }

        var note = string.Join(' ', new[] { badge, marker }.Where(part => part is not null));
        var headLength = SessionLogLayout.Format(line with { OriginalText = string.Empty, TranslatedText = null }).Length;
        List<LineRun> result = [new(full[..(headLength - note.Length)], LineInk.Plain)];
        if (badge is not null)
        {
            result.Add(new LineRun(marker is null ? badge : badge + " ", LineInk.Dim));
        }

        if (marker is not null)
        {
            result.Add(new LineRun(marker, line.State == LineState.Failed ? LineInk.Alert : LineInk.Dim));
        }

        result.Add(new LineRun(full[headLength..], LineInk.Plain));
        return result;
    }
}
