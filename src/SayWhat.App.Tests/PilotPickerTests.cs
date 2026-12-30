using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SayWhat.App.PilotPicker;
using SayWhat.App.Resources;
using SayWhat.Core.LogIngest;

namespace SayWhat.App.Tests;

public sealed class PilotPickerTests
{
    private static readonly IReadOnlyList<LivePilot> TwoPilots =
    [
        Pilot("Alpha One", ("local", "Local"), ("corp_1", "Corp"), ("private_2", "Zed Friend")),
        Pilot("Bravo Two", ("fleet_3", "Fleet"), ("local", "Local")),
    ];

    [Fact]
    public void Dialog_ShowsItsTitleHintAndButtons()
    {
        var (title, hint, select, cancel) = StaThread.Run(() =>
        {
            var window = new PilotPickerWindow(() => []);
            return (
                window.Title,
                Named<TextBlock>(window, "Hint").Text,
                (string)Named<Button>(window, "SelectButton").Content,
                (string)Named<Button>(window, "CancelButton").Content);
        });

        Assert.Equal(Strings.PilotPickerTitle, title);
        Assert.Equal(Strings.PilotPickerHint, hint);
        Assert.Equal(Strings.PilotPickerSelect, select);
        Assert.Equal(Strings.PilotPickerCancel, cancel);
    }

    [Fact]
    public void Channels_AreShownUnderTheirPilotsHeading()
    {
        var shown = StaThread.Run(() => Texts(Named<ListBox>(Loaded(TwoPilots), "Channels")));

        Assert.Equal(["Alpha One", "Local", "Corp", "Zed Friend", "Bravo Two", "Fleet", "Local"], shown);
    }

    [Fact]
    public void PrivateConversation_IsListed()
    {
        var ids = StaThread.Run(() => Named<ListBox>(Loaded(TwoPilots), "Channels")
            .Items.Cast<LiveChannel>().Select(channel => channel.ChannelId).ToArray());

        Assert.Contains("private_2", ids);
    }

    [Fact]
    public void NoLivePilot_LeavesTheListEmptyWithNoMessage()
    {
        var (count, shown) = StaThread.Run(() =>
        {
            var list = Named<ListBox>(Loaded([]), "Channels");
            return (list.Items.Count, Texts(list));
        });

        Assert.Equal(0, count);
        Assert.Empty(shown);
    }

    [Fact]
    public void Listing_RunsOffTheInterfaceThread()
    {
        var (completedWhileBlocked, listedOn, interfaceThread, count) = StaThread.Run(() =>
        {
            using var release = new ManualResetEventSlim();
            var thread = 0;
            var window = new PilotPickerWindow(() =>
            {
                thread = Environment.CurrentManagedThreadId;
                release.Wait(TimeSpan.FromSeconds(60));
                return TwoPilots;
            });
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var early = window.Listing.IsCompleted;
            release.Set();
            Pump(window.Listing);
            return (early, thread, Environment.CurrentManagedThreadId, Named<ListBox>(window, "Channels").Items.Count);
        });

        Assert.False(completedWhileBlocked);
        Assert.NotEqual(interfaceThread, listedOn);
        Assert.Equal(5, count);
    }

    [Fact]
    public void NothingIsSelectedAutomatically()
    {
        var (selected, chosen, closed) = StaThread.Run(() =>
        {
            var window = Loaded([Pilot("Alpha One", ("local", "Local"))]);
            var wasClosed = TrackClose(window);
            var item = Named<ListBox>(window, "Channels").SelectedItem;
            window.HandleKey(Key.Enter);
            Click(Named<Button>(window, "SelectButton"));
            return (item, window.Selected, wasClosed());
        });

        Assert.Null(selected);
        Assert.Null(chosen);
        Assert.False(closed);
    }

    [Theory]
    [InlineData("button")]
    [InlineData("enter")]
    [InlineData("double-click")]
    public void Selecting_ReturnsThatPilotAndChannelAndCloses(string how)
    {
        var (chosen, closed) = StaThread.Run(() =>
        {
            var window = Loaded(TwoPilots);
            var wasClosed = TrackClose(window);
            var list = Named<ListBox>(window, "Channels");
            var channel = (LiveChannel)list.Items[3];
            list.SelectedItem = channel;
            switch (how)
            {
                case "button":
                    Click(Named<Button>(window, "SelectButton"));
                    break;
                case "enter":
                    Assert.True(window.HandleKey(Key.Enter));
                    break;
                default:
                    DoubleClick(list, Descendants(list).OfType<TextBlock>().Single(text => ReferenceEquals(text.DataContext, channel)));
                    break;
            }

            return (window.Selected, wasClosed());
        });

        Assert.Equal(TwoPilots[1].Channels[0], chosen);
        Assert.True(closed);
    }

    [Fact]
    public void DoubleClickOnAHeading_SelectsNothing()
    {
        var (chosen, closed) = StaThread.Run(() =>
        {
            var window = Loaded(TwoPilots);
            var wasClosed = TrackClose(window);
            var list = Named<ListBox>(window, "Channels");
            list.SelectedIndex = 0;
            DoubleClick(list, Descendants(list).OfType<TextBlock>().First(text => text.Text == "Bravo Two"));
            return (window.Selected, wasClosed());
        });

        Assert.Null(chosen);
        Assert.False(closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancelling_ClosesWithNothingSelected(bool escape)
    {
        var (chosen, closed) = StaThread.Run(() =>
        {
            var window = Loaded(TwoPilots);
            var wasClosed = TrackClose(window);
            Named<ListBox>(window, "Channels").SelectedIndex = 1;
            if (escape)
            {
                Assert.True(window.HandleKey(Key.Escape));
            }
            else
            {
                Click(Named<Button>(window, "CancelButton"));
            }

            return (window.Selected, wasClosed());
        });

        Assert.Null(chosen);
        Assert.True(closed);
    }

    private static LivePilot Pilot(string listener, params (string Id, string Name)[] channels) =>
        new(listener, [.. channels.Select(channel => new LiveChannel(
            listener,
            channel.Id,
            channel.Name,
            $"{listener}-{channel.Id}.txt",
            $"{listener}-local.txt",
            null))]);

    private static PilotPickerWindow Loaded(IReadOnlyList<LivePilot> pilots)
    {
        var window = new PilotPickerWindow(() => pilots);
        window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Pump(window.Listing);
        var content = (FrameworkElement)window.Content;
        content.Measure(new System.Windows.Size(360, 440));
        content.Arrange(new Rect(0, 0, 360, 440));
        content.UpdateLayout();
        return window;
    }

    private static void Pump(Task task)
    {
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static Func<bool> TrackClose(PilotPickerWindow window)
    {
        var closed = false;
        window.Closed += (_, _) => closed = true;
        return () => closed;
    }

    private static T Named<T>(FrameworkElement window, string name) => (T)window.FindName(name);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void DoubleClick(ListBox list, DependencyObject source) =>
        list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = Control.MouseDoubleClickEvent,
            Source = source,
        });

    private static string[] Texts(ListBox list) => [.. Descendants(list).OfType<TextBlock>().Select(text => text.Text)];

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
            {
                yield return descendant;
            }
        }
    }
}
