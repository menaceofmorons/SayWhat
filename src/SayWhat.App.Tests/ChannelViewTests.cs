using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using SayWhat.App.Channel;
using SayWhat.App.Resources;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.SessionLogs;

namespace SayWhat.App.Tests;

public sealed class ChannelViewTests
{
    private const double Width = 400;
    private const double Height = 200;

    [Theory]
    [InlineData(LineState.PassThrough, "[12:00:00] Pilot > original")]
    [InlineData(LineState.PassThroughTranslationOff, "[12:00:00] Pilot > original")]
    [InlineData(LineState.SameLanguage, "[12:00:00] Pilot > original")]
    [InlineData(LineState.LanguageUnknown, "[12:00:00] Pilot > ? original")]
    [InlineData(LineState.Pending, "[12:00:00] Pilot > RU … original")]
    [InlineData(LineState.Translated, "[12:00:00] Pilot > RU translated")]
    [InlineData(LineState.Failed, "[12:00:00] Pilot > RU ✕ original")]
    public void EachState_ShowsTheSameTextAsTheSessionLog(LineState state, string expected)
    {
        var line = Make(1, state) with { TranslatedText = state == LineState.Translated ? "translated" : null };

        var segments = new ChannelLineItem(line).Segments;

        Assert.Equal(expected, string.Concat(segments.Select(segment => segment.Text)));
        Assert.Equal(expected, SessionLogLayout.Format(line));
    }

    [Theory]
    [InlineData(LineState.Pending, "RU |Dim", "…|Dim")]
    [InlineData(LineState.Failed, "RU |Dim", "✕|Alert")]
    [InlineData(LineState.LanguageUnknown, "?|Dim", null)]
    [InlineData(LineState.Translated, "RU|Dim", null)]
    public void BadgeAndMarker_AreStyledApartFromTheText(LineState state, string first, string? second)
    {
        var segments = new ChannelLineItem(Make(1, state)).Segments;

        var styled = segments.Where(segment => segment.Ink != LineInk.Plain).Select(segment => $"{segment.Text}|{segment.Ink}");

        Assert.Equal(new[] { first, second }.OfType<string>(), styled);
    }

    [Fact]
    public void SystemLine_IsWhollyRed()
    {
        var line = Make(1, LineState.PassThrough) with { Kind = LineKind.SystemMessage, Speaker = "EVE System" };

        var segment = Assert.Single(new ChannelLineItem(line).Segments);

        Assert.Equal(new LineRun("[12:00:00] EVE System > original", LineInk.Alert), segment);
    }

    [Fact]
    public void UnparseableLine_IsShownAsRead()
    {
        var line = Make(1, LineState.PassThrough) with
        {
            Kind = LineKind.Unparseable,
            TimestampText = null,
            Speaker = null,
            OriginalText = "garbled",
        };

        Assert.Equal(new LineRun("garbled", LineInk.Plain), Assert.Single(new ChannelLineItem(line).Segments));
    }

    [Fact]
    public void PostedLines_AreAppliedTogetherOnTheInterfaceThread()
    {
        var (beforePump, afterPump) = StaThread.Run(() =>
        {
            var view = new ChannelView(_ => { });
            Task.Run(
                () =>
                {
                    view.Post(Added(1));
                    view.Post(Added(2));
                },
                TestContext.Current.CancellationToken).Wait(TestContext.Current.CancellationToken);
            var before = List(view).Items.Count;
            Pump();
            return (before, List(view).Items.Count);
        });

        Assert.Equal(0, beforePump);
        Assert.Equal(2, afterPump);
    }

    [Fact]
    public void BackFill_UpdatesTheLineInPlace()
    {
        var (texts, sameRow, selected) = StaThread.Run(() =>
        {
            var view = Shown(3, LineState.Pending);
            var list = List(view);
            var second = list.Items[1];
            list.SelectedItems.Add(second);

            view.Post(new LineChange(LineChangeKind.Updated, Make(2, LineState.Translated) with { TranslatedText = "hello" }));
            Settle(view);

            return (Texts(view), ReferenceEquals(second, list.Items[1]), list.SelectedItems.Count);
        });

        Assert.Equal(
            ["[12:00:00] Pilot > RU … original", "[12:00:00] Pilot > RU hello", "[12:00:00] Pilot > RU … original"],
            texts);
        Assert.True(sameRow);
        Assert.Equal(1, selected);
    }

    [Fact]
    public void NewLines_AreFollowed()
    {
        var (following, atEnd, button) = StaThread.Run(() =>
        {
            var view = Shown(50);
            view.Post(Added(51));
            Settle(view);
            return (view.IsFollowing, AtEnd(view), Jump(view).Visibility);
        });

        Assert.True(following);
        Assert.True(atEnd);
        Assert.Equal(Visibility.Collapsed, button);
    }

    [Fact]
    public void ScrolledUp_TheViewHoldsItsPlaceUntilJumpToLatest()
    {
        var seen = StaThread.Run(() =>
        {
            var view = Shown(50, LineState.Pending);
            var scroller = Scroller(view);
            scroller.ScrollToVerticalOffset(scroller.ScrollableHeight / 2);
            Settle(view);
            var held = (view.IsFollowing, Jump(view).Visibility, Jump(view).Content, Top: TopLine(view));

            view.Post(Added(51));
            var longLine = Make(held.Top.Item1.Sequence - 1, LineState.Translated) with { TranslatedText = string.Join(' ', Enumerable.Repeat("long", 200)) };
            view.Post(new LineChange(LineChangeKind.Updated, longLine));
            Settle(view);
            var after = (view.IsFollowing, Top: TopLine(view));

            Jump(view).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Settle(view);
            return (held, after, jumped: (view.IsFollowing, AtEnd(view), Jump(view).Visibility));
        });

        Assert.False(seen.held.IsFollowing);
        Assert.Equal(Visibility.Visible, seen.held.Visibility);
        Assert.Equal(Strings.JumpToLatest, seen.held.Content);
        Assert.False(seen.after.IsFollowing);
        Assert.Equal(seen.held.Top, seen.after.Top);
        Assert.Equal((true, true, Visibility.Collapsed), seen.jumped);
    }

    [Fact]
    public void ScrollBarTrack_PagesTheView()
    {
        var (moved, viewport) = StaThread.Run(() =>
        {
            var view = Shown(100);
            var scroller = Scroller(view);
            var bar = Descendants<ScrollBar>(view).Single(candidate => candidate.Orientation == Orientation.Vertical);
            var track = Descendants<Track>(bar).Single();
            var before = scroller.VerticalOffset;

            Assert.Same(ScrollBar.PageDownCommand, track.IncreaseRepeatButton.Command);
            ((System.Windows.Input.RoutedCommand)track.DecreaseRepeatButton.Command).Execute(null, track.DecreaseRepeatButton);
            Settle(view);

            return (before - scroller.VerticalOffset, scroller.ViewportHeight);
        });

        Assert.Equal(viewport, moved, 1.0);
    }

    [Fact]
    public void Copy_TakesWholeSelectedLinesInViewOrder()
    {
        var copied = StaThread.Run(() =>
        {
            var written = new List<string>();
            var view = Shown(3, LineState.Failed, written.Add);
            var list = List(view);

            view.CopySelected();
            list.SelectedItems.Add(list.Items[2]);
            list.SelectedItems.Add(list.Items[0]);
            view.CopySelected();

            return written;
        });

        Assert.Equal(
            [$"[12:00:00] Pilot > RU ✕ original{Environment.NewLine}[12:00:00] Pilot > RU ✕ original"],
            copied);
    }

    [Fact]
    public void Clear_EmptiesTheViewIncludingQueuedLinesAndFollowsAgain()
    {
        var (count, following, after) = StaThread.Run(() =>
        {
            var view = Shown(50);
            Scroller(view).ScrollToTop();
            Settle(view);
            view.Post(Added(51));

            view.Clear();
            var cleared = (List(view).Items.Count, view.IsFollowing);
            view.Post(Added(1));
            Settle(view);

            return (cleared.Count, cleared.IsFollowing, List(view).Items.Count);
        });

        Assert.Equal(0, count);
        Assert.True(following);
        Assert.Equal(1, after);
    }

    [Fact]
    public void LongSession_CreatesOnlyVisibleRows()
    {
        var (lines, rows, atEnd) = StaThread.Run(() =>
        {
            var view = Shown(20_000);
            return (List(view).Items.Count, Descendants<ListBoxItem>(view).Count(), AtEnd(view));
        });

        Assert.Equal(20_000, lines);
        Assert.InRange(rows, 1, 100);
        Assert.True(atEnd);
    }

    [Fact]
    public void WrappedRows_AreIndentedByAboutOneCharacter()
    {
        var (lefts, indent) = StaThread.Run(() =>
        {
            var line = Make(1, LineState.PassThrough) with { OriginalText = string.Join(' ', Enumerable.Repeat("word", 60)) };
            var text = new HangingLineText { Segments = new ChannelLineItem(line).Segments, FontSize = 20 };
            Layout(text);
            var starts = GlyphRuns(VisualTreeHelper.GetDrawing(text))
                .GroupBy(run => run.BaselineOrigin.Y)
                .OrderBy(row => row.Key)
                .Select(row => row.Min(run => run.BaselineOrigin.X))
                .ToArray();
            return (starts, text.FontSize * HangingLineText.IndentShare);
        });

        Assert.True(lefts.Length > 2);
        Assert.Equal(0, lefts[0], 1.0);
        Assert.All(lefts.Skip(1), left => Assert.Equal(indent, left, 1.0));
    }

    [Fact]
    public void TextSize_ReachesTheRows()
    {
        var (small, large) = StaThread.Run(() =>
        {
            var view = Shown(1);
            var row = Descendants<HangingLineText>(view).Single();
            view.FontSize = 9;
            Settle(view);
            var before = row.ActualHeight;
            view.FontSize = 18;
            Settle(view);
            return (before, row.ActualHeight);
        });

        Assert.True(large > small * 1.5);
    }

    [Fact]
    public void Lines_AreDrawnInTheChannelFont()
    {
        var families = StaThread.Run(() =>
        {
            var row = Descendants<HangingLineText>(Shown(1)).Single();
            return GlyphRuns(VisualTreeHelper.GetDrawing(row))
                .SelectMany(run => run.GlyphTypeface.FamilyNames.Values)
                .Distinct()
                .ToArray();
        });

        Assert.Equal(["Bahnschrift"], families);
    }

    private static Line Make(int sequence, LineState state = LineState.PassThrough) => new(
        new LineId(sequence, sequence * 100L),
        "2026.01.01 12:00:00",
        new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
        "Pilot",
        LineKind.OtherPilot,
        "original",
        "ru",
        0.9,
        state,
        null,
        null);

    private static LineChange Added(int sequence) => new(LineChangeKind.Added, Make(sequence));

    private static ChannelView Shown(int lines, LineState state = LineState.PassThrough, Action<string>? clipboard = null)
    {
        var view = new ChannelView(clipboard ?? (_ => { }));
        Layout(view);
        for (var sequence = 1; sequence <= lines; sequence++)
        {
            view.Post(new LineChange(LineChangeKind.Added, Make(sequence, state)));
        }

        Settle(view);
        return view;
    }

    private static void Layout(UIElement element)
    {
        element.Measure(new Size(Width, Height));
        element.Arrange(new Rect(0, 0, Width, Height));
        element.UpdateLayout();
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Settle(ChannelView view)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Pump();
            view.UpdateLayout();
        }
    }

    private static ListBox List(ChannelView view) => (ListBox)view.FindName("Lines");

    private static Button Jump(ChannelView view) => (Button)view.FindName("Jump");

    private static ScrollViewer Scroller(ChannelView view) => Descendants<ScrollViewer>(view).Single();

    private static bool AtEnd(ChannelView view)
    {
        var scroller = Scroller(view);
        return scroller.ScrollableHeight > 0 && scroller.VerticalOffset >= scroller.ScrollableHeight - 1;
    }

    private static string[] Texts(ChannelView view) =>
        List(view).Items.Cast<ChannelLineItem>()
            .Select(item => string.Concat(item.Segments.Select(segment => segment.Text)))
            .ToArray();

    private static (LineId, double) TopLine(ChannelView view)
    {
        var scroller = Scroller(view);
        return Descendants<ListBoxItem>(view)
            .Select(row => (Row: row, Top: row.TranslatePoint(new Point(), scroller).Y))
            .Where(row => row.Row.IsVisible || row.Row.ActualHeight > 0)
            .Where(row => row.Top + row.Row.ActualHeight > 0)
            .OrderBy(row => row.Top)
            .Select(row => (((ChannelLineItem)row.Row.DataContext).Line.LineId, Math.Round(row.Top)))
            .First();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var inner in Descendants<T>(child))
            {
                yield return inner;
            }
        }
    }

    private static IEnumerable<GlyphRun> GlyphRuns(Drawing drawing) => drawing switch
    {
        DrawingGroup group => group.Children.SelectMany(GlyphRuns),
        GlyphRunDrawing run => [run.GlyphRun],
        _ => [],
    };
}
