using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using SayWhat.App.Banners;
using SayWhat.App.Resources;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;
using Button = System.Windows.Controls.Button;

namespace SayWhat.App.Tests;

public sealed class BannerStripTests
{
    private const long Megabyte = 1024 * 1024;

    [Fact]
    public void WithNoWarning_IsHidden() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();

        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        Assert.Empty(Texts(strip));
        return true;
    });

    [Fact]
    public void Missing_NamesWhatIsMissingAndGoesWhenNothingIs() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();

        strip.ShowMissing([ReferenceItem.ReferenceData, ReferenceItem.Detector]);
        Assert.Equal([Strings.BannerMissingReferenceDataAndDetector], Texts(strip));
        strip.ShowMissing([ReferenceItem.Detector]);
        Assert.Equal([Strings.BannerMissingDetector], Texts(strip));
        strip.ShowMissing([ReferenceItem.ReferenceData]);
        Assert.Equal([Strings.BannerMissingReferenceData], Texts(strip));
        Assert.Empty(Buttons(strip, 0));
        strip.ShowMissing([]);

        Assert.Empty(Texts(strip));
        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        return true;
    });

    [Fact]
    public void Rows_StackMostUrgentFirstWhateverTheOrderRaised() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();

        strip.ShowDownload(new DownloadProgress(ModelItem.DetectorId, 1, 4));
        strip.ShowUnreadableLines();
        strip.ShowSessionNotStarted("Fleet");
        strip.ShowLowDisk(true);
        strip.ShowMissing([ReferenceItem.Detector]);
        strip.ShowDownload(new DownloadProgress("lite/ru-en", 1, 2));

        Assert.Equal(Visibility.Visible, strip.Visibility);
        Assert.Equal(
            [
                Strings.BannerMissingDetector,
                Strings.BannerLowDisk,
                string.Format(Strings.BannerSessionNotStarted, "Fleet"),
                Strings.BannerUnreadableLines,
                string.Format(Strings.BannerDownloadPercent, Strings.DownloadItemDetector, 25),
                string.Format(Strings.BannerDownloadPercent, string.Format(Strings.DownloadItemLanguagePair, "RU", "EN"), 50),
            ],
            Texts(strip));
        return true;
    });

    [Fact]
    public void Download_UpdatesItsRowAndGoesWhenItEnds() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();

        strip.ShowDownload(new DownloadProgress(ModelItem.ReferenceDataId, 3 * Megabyte, 10 * Megabyte));
        strip.ShowDownload(new DownloadProgress("lite/de-en", 2 * Megabyte, null));
        strip.ShowDownload(new DownloadProgress(ModelItem.ReferenceDataId, 5 * Megabyte, null));

        Assert.Equal(
            [
                string.Format(Strings.BannerDownloadMegabytes, Strings.DownloadItemReferenceData, 5),
                string.Format(Strings.BannerDownloadMegabytes, string.Format(Strings.DownloadItemLanguagePair, "DE", "EN"), 2),
            ],
            Texts(strip));
        strip.EndDownload(ModelItem.ReferenceDataId);
        strip.EndDownload("lite/de-en");
        strip.EndDownload(ModelItem.DetectorId);
        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        return true;
    });

    [Fact]
    public void LowDisk_RetriesAndCanBeDismissedUntilRaisedAgain() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();
        var retries = 0;
        strip.RetryRequested += () => retries++;

        strip.ShowLowDisk(true);
        Click(strip, 0, Strings.BannerRetry);
        Assert.Equal(1, retries);
        Assert.Equal([Strings.BannerLowDisk], Texts(strip));
        Click(strip, 0, Strings.BannerDismiss);
        Assert.Empty(Texts(strip));
        strip.ShowLowDisk(true);
        Assert.Equal([Strings.BannerLowDisk], Texts(strip));
        strip.ShowLowDisk(false);

        Assert.Empty(Texts(strip));
        return true;
    });

    [Fact]
    public void UnreadableLinesAndSessionNotStarted_AreDismissedOrCleared() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();

        strip.ShowUnreadableLines();
        strip.ShowUnreadableLines();
        strip.ShowSessionNotStarted("Corp");
        Assert.Equal(2, Texts(strip).Length);
        Click(strip, 1, Strings.BannerDismiss);
        Click(strip, 0, Strings.BannerDismiss);
        Assert.Empty(Texts(strip));
        strip.ShowUnreadableLines();
        strip.ShowSessionNotStarted("Corp");
        strip.ClearSessionNotStarted();
        strip.ClearUnreadableLines();

        Assert.Empty(Texts(strip));
        return true;
    });

    [Fact]
    public void PostedProgress_QueuesOneInterfaceUpdateForTheLatestOfEachItem() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();
        var queued = 0;
        strip.Dispatcher.Hooks.OperationPosted += (_, _) => Interlocked.Increment(ref queued);

        var downloads = new Thread(() =>
        {
            for (var percent = 1; percent <= 50; percent++)
            {
                strip.PostDownload(new DownloadProgress(ModelItem.DetectorId, percent, 100));
                strip.PostDownload(new DownloadProgress("lite/ru-en", percent * 2, 100));
            }
        });
        downloads.Start();
        downloads.Join();
        var queuedByProgress = queued;
        Drain(strip);

        Assert.Equal(1, queuedByProgress);
        Assert.Equal(
            [
                string.Format(Strings.BannerDownloadPercent, Strings.DownloadItemDetector, 50),
                string.Format(Strings.BannerDownloadPercent, string.Format(Strings.DownloadItemLanguagePair, "RU", "EN"), 100),
            ],
            Texts(strip));
        return true;
    });

    [Fact]
    public void PostedProgress_UpdatesAgainAfterTheLastUpdateRan() => StaThread.Run(() =>
    {
        var strip = new BannerStrip();

        strip.PostDownload(new DownloadProgress(ModelItem.DetectorId, 1, 4));
        Drain(strip);
        strip.PostDownload(new DownloadProgress(ModelItem.DetectorId, 3, 4));
        Drain(strip);

        Assert.Equal(
            [string.Format(Strings.BannerDownloadPercent, Strings.DownloadItemDetector, 75)],
            Texts(strip));
        return true;
    });

    private static void Drain(BannerStrip strip) =>
        strip.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    internal static string[] Texts(BannerStrip strip) =>
        [.. strip.Children.Cast<Border>().Select(row => Content(row).Children.OfType<TextBlock>().Single().Text)];

    private static DockPanel Content(Border row) => (DockPanel)row.Child;

    private static Button[] Buttons(BannerStrip strip, int row) =>
        [.. Content((Border)strip.Children[row]).Children.OfType<StackPanel>().Single().Children.Cast<Button>()];

    internal static void Click(BannerStrip strip, int row, string label) =>
        Buttons(strip, row).Single(button => (string)button.Content == label)
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
}
