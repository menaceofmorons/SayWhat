using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SayWhat.App.Resources;
using SayWhat.App.Shell;
using SayWhat.Core.LogIngest;

namespace SayWhat.App.PilotPicker;

public partial class PilotPickerWindow : System.Windows.Window
{
    private readonly Func<IReadOnlyList<LivePilot>> listPilots;

    public PilotPickerWindow(Func<IReadOnlyList<LivePilot>> listPilots)
    {
        this.listPilots = listPilots;
        InitializeComponent();
        FontSize = ShellAppearance.BaseFontSize;
        Title = Strings.PilotPickerTitle;
        Hint.Text = Strings.PilotPickerHint;
        SelectButton.Content = Strings.PilotPickerSelect;
        CancelButton.Content = Strings.PilotPickerCancel;
        Loaded += OnLoaded;
    }

    public LiveChannel? Selected { get; private set; }

    public Task Listing { get; private set; } = Task.CompletedTask;

    public bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.Escape:
                Close();
                return true;
            case Key.Enter when !CancelButton.IsKeyboardFocused:
                ChooseSelected();
                return true;
            default:
                return false;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        Listing = ListAsync();
        await Listing;
    }

    private async Task ListAsync()
    {
        var pilots = await Task.Run(listPilots);
        await Dispatcher.InvokeAsync(() => ShowPilots(pilots));
    }

    private void ShowPilots(IReadOnlyList<LivePilot> pilots)
    {
        var view = new ListCollectionView(pilots.SelectMany(pilot => pilot.Channels).ToList());
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(LiveChannel.Listener)));
        Channels.ItemsSource = view;
        Channels.Focus();
    }

    private void ChooseSelected()
    {
        if (Channels.SelectedItem is LiveChannel channel)
        {
            Choose(channel);
        }
    }

    private void Choose(LiveChannel channel)
    {
        Selected = channel;
        Close();
    }

    private void Channels_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left
            && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(Channels, source) is ListBoxItem { DataContext: LiveChannel channel })
        {
            Choose(channel);
        }
    }

    private void Select_Click(object sender, RoutedEventArgs e) => ChooseSelected();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        e.Handled = HandleKey(e.Key);
}
