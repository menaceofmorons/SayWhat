using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SayWhat.App.Resources;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;

namespace SayWhat.App.Banners;

public sealed class BannerStrip : StackPanel
{
    private const long BytesPerMegabyte = 1024 * 1024;

    private readonly List<BannerRow> rows = [];
    private readonly OrderedDictionary<string, DownloadProgress> pending = new(StringComparer.Ordinal);

    public BannerStrip() => Visibility = Visibility.Collapsed;

    private enum Urgency
    {
        Missing,
        LowDisk,
        SessionNotStarted,
        UnreadableLines,
        Download,
    }

    public event Action? RetryRequested;

    public void ShowMissing(IReadOnlyList<ReferenceItem> missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        if (missing.Count == 0)
        {
            Remove(Urgency.Missing);
            return;
        }

        var text = missing.Count > 1
            ? Strings.BannerMissingReferenceDataAndDetector
            : missing[0] == ReferenceItem.Detector
                ? Strings.BannerMissingDetector
                : Strings.BannerMissingReferenceData;
        Show(Urgency.Missing, text);
    }

    public void ShowLowDisk(bool lowDisk)
    {
        if (lowDisk)
        {
            Show(Urgency.LowDisk, Strings.BannerLowDisk, retry: true, dismissible: true);
        }
        else
        {
            Remove(Urgency.LowDisk);
        }
    }

    public void ShowSessionNotStarted(string channelName) => Show(
        Urgency.SessionNotStarted,
        Format(Strings.BannerSessionNotStarted, channelName),
        dismissible: true);

    public void ClearSessionNotStarted() => Remove(Urgency.SessionNotStarted);

    public void ShowUnreadableLines() =>
        Show(Urgency.UnreadableLines, Strings.BannerUnreadableLines, dismissible: true);

    public void ClearUnreadableLines() => Remove(Urgency.UnreadableLines);

    public void ShowDownload(DownloadProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var name = NameOf(progress.ItemId);
        var text = progress.ItemId != ModelItem.ReferenceDataId && progress.TotalBytes is > 0 and var total
            ? Format(Strings.BannerDownloadPercent, name, Math.Min(100, progress.BytesReceived * 100 / total))
            : Format(Strings.BannerDownloadMegabytes, name, progress.BytesReceived / BytesPerMegabyte);
        Show(Urgency.Download, text, progress.ItemId);
    }

    public void PostDownload(DownloadProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        lock (pending)
        {
            var scheduled = pending.Count > 0;
            pending[progress.ItemId] = progress;
            if (scheduled)
            {
                return;
            }
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, ShowPendingDownloads);
    }

    public void EndDownload(string itemId) => Remove(Urgency.Download, itemId);

    private void ShowPendingDownloads()
    {
        DownloadProgress[] latest;
        lock (pending)
        {
            latest = [.. pending.Values];
            pending.Clear();
        }

        foreach (var progress in latest)
        {
            ShowDownload(progress);
        }
    }

    private static string Format(string format, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, format, values);

    private static string NameOf(string itemId) => itemId switch
    {
        ModelItem.ReferenceDataId => Strings.DownloadItemReferenceData,
        ModelItem.DetectorId => Strings.DownloadItemDetector,
        _ => PairNameOf(itemId),
    };

    private static string PairNameOf(string itemId)
    {
        var codes = itemId[(itemId.LastIndexOf('/') + 1)..].ToUpperInvariant().Split('-');
        return codes.Length == 2 ? Format(Strings.DownloadItemLanguagePair, codes[0], codes[1]) : itemId;
    }

    private BannerRow? Find(Urgency urgency, string? item) =>
        rows.Find(row => row.Urgency == urgency && row.Item == item);

    private void Show(Urgency urgency, string text, string? item = null, bool retry = false, bool dismissible = false)
    {
        if (Find(urgency, item) is { } shown)
        {
            shown.Text = text;
            return;
        }

        var row = new BannerRow(urgency, item) { Text = text };
        if (retry)
        {
            row.AddButton(Strings.BannerRetry, () => RetryRequested?.Invoke());
        }

        if (dismissible)
        {
            row.AddButton(Strings.BannerDismiss, () => Remove(urgency, item));
        }

        var after = rows.FindIndex(other => other.Urgency > urgency);
        var index = after < 0 ? rows.Count : after;
        rows.Insert(index, row);
        Children.Insert(index, row);
        Visibility = Visibility.Visible;
    }

    private void Remove(Urgency urgency, string? item = null)
    {
        if (Find(urgency, item) is { } row)
        {
            rows.Remove(row);
            Children.Remove(row);
            Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private sealed class BannerRow : Border
    {
        private readonly TextBlock message = new()
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal };

        public BannerRow(Urgency urgency, string? item)
        {
            Urgency = urgency;
            Item = item;
            var content = new DockPanel();
            DockPanel.SetDock(buttons, Dock.Right);
            content.Children.Add(buttons);
            content.Children.Add(message);
            Child = content;
            Padding = new Thickness(6, 3, 6, 3);
            BorderThickness = new Thickness(0, 0, 0, 1);
            SetResourceReference(BorderBrushProperty, "Brush.Border");
        }

        public Urgency Urgency { get; }

        public string? Item { get; }

        public string Text
        {
            get => message.Text;
            set => message.Text = value;
        }

        public void AddButton(string label, Action clicked)
        {
            var button = new Button { Content = label, Focusable = false, Margin = new Thickness(6, 0, 0, 0) };
            button.Click += (_, _) => clicked();
            buttons.Children.Add(button);
        }
    }
}
