using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SayWhat.App.Resources;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;

namespace SayWhat.App.Channel;

public partial class ChannelView : System.Windows.Controls.UserControl
{
    private const double EndTolerance = 1;

    private readonly ObservableCollection<ChannelLineItem> items = [];
    private readonly Dictionary<LineId, ChannelLineItem> itemsById = [];
    private readonly Queue<LineChange?> pending = new();
    private readonly Action<string> writeClipboard;
    private bool scheduled;
    private bool following = true;

    public ChannelView()
        : this(System.Windows.Clipboard.SetText)
    {
    }

    public ChannelView(Action<string> writeClipboard)
    {
        this.writeClipboard = writeClipboard;
        InitializeComponent();
        Lines.ItemTemplate = RowTemplate();
        Lines.ItemsSource = items;
        Jump.Content = Strings.JumpToLatest;
    }

    public bool IsFollowing => following;

    public void Post(LineChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Enqueue(change);
    }

    public void Clear()
    {
        Enqueue(null);
        if (Dispatcher.CheckAccess())
        {
            ApplyPending();
        }
    }

    public void JumpToLatest()
    {
        Follow(true);
        FindScroller(Lines)?.ScrollToEnd();
    }

    public void CopySelected()
    {
        var selected = Lines.SelectedItems.Cast<ChannelLineItem>().ToHashSet();
        if (selected.Count > 0)
        {
            writeClipboard(string.Join(Environment.NewLine, items.Where(selected.Contains).Select(item => item.DisplayText)));
        }
    }

    private DataTemplate RowTemplate()
    {
        var row = new FrameworkElementFactory(typeof(HangingLineText));
        row.SetBinding(HangingLineText.SegmentsProperty, new System.Windows.Data.Binding(nameof(ChannelLineItem.Segments)));
        row.SetValue(HangingLineText.DimBrushProperty, FindResource("Brush.Channel.Dim"));
        row.SetValue(HangingLineText.AlertBrushProperty, FindResource("Brush.Channel.Alert"));
        return new DataTemplate(typeof(ChannelLineItem)) { VisualTree = row };
    }

    private void Enqueue(LineChange? change)
    {
        lock (pending)
        {
            pending.Enqueue(change);
            if (scheduled)
            {
                return;
            }

            scheduled = true;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Background, ApplyPending);
    }

    private void ApplyPending()
    {
        LineChange?[] batch;
        lock (pending)
        {
            batch = [.. pending];
            pending.Clear();
            scheduled = false;
        }

        foreach (var change in batch)
        {
            if (change is null)
            {
                RemoveAll();
            }
            else
            {
                Apply(change);
            }
        }
    }

    private void Apply(LineChange change)
    {
        if (itemsById.TryGetValue(change.Line.LineId, out var existing))
        {
            existing.Line = change.Line;
        }
        else if (change.Kind == LineChangeKind.Added)
        {
            var item = new ChannelLineItem(change.Line);
            itemsById.Add(change.Line.LineId, item);
            items.Add(item);
        }
    }

    private void RemoveAll()
    {
        itemsById.Clear();
        items.Clear();
        Follow(true);
    }

    private void Follow(bool follow)
    {
        following = follow;
        Jump.Visibility = follow ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Lines_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var scroller = (ScrollViewer)e.OriginalSource;
        if (scroller.VerticalOffset >= scroller.ScrollableHeight - EndTolerance)
        {
            Follow(true);
        }
        else if (e.VerticalChange < 0)
        {
            Follow(false);
        }
        else if (following)
        {
            scroller.ScrollToEnd();
        }
    }

    private void Jump_Click(object sender, RoutedEventArgs e) => JumpToLatest();

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if ((child as ScrollViewer ?? FindScroller(child)) is { } scroller)
            {
                return scroller;
            }
        }

        return null;
    }
}
