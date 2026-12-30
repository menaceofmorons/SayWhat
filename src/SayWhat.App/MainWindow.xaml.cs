using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using SayWhat.App.Banners;
using SayWhat.App.Channel;
using SayWhat.App.Interop;
using SayWhat.App.Menu;
using SayWhat.App.Shell;
using SayWhat.Core.Settings;

namespace SayWhat.App;

public partial class MainWindow : System.Windows.Window
{
    private readonly ShellAppearance appearance;

    public MainWindow(ShellAppearance appearance, Action<string>? writeClipboard = null)
    {
        this.appearance = appearance;
        InitializeComponent();
        Lines = writeClipboard is null ? new ChannelView() : new ChannelView(writeClipboard);
        Content = Layout();
        Banners.RetryRequested += () => Commands.Invoke(ShellCommand.RetryDownloads);
        Title = Session.WindowTitle;
        Session.Changed += () => Title = Session.WindowTitle;
        ApplyView(appearance.Shown);
        appearance.Changed += ApplyView;
        ConnectCommands();
    }

    public ShellCommands Commands { get; } = new();

    public ChannelView Lines { get; }

    public BannerStrip Banners { get; } = new();

    public ShownSession Session { get; } = new();

    public bool HandleShortcut(Key key, ModifierKeys modifiers, bool repeated = false)
    {
        if (KeyboardShortcuts.Find(key, modifiers) is not { } command)
        {
            return false;
        }

        return repeated && command == ShellCommand.SwitchTranslation
            ? Commands.IsConnected(command)
            : Commands.Invoke(command);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowStyleInterop.RemoveMaximizeBox(new WindowInteropHelper(this).Handle);
    }

    private DockPanel Layout()
    {
        var layout = new DockPanel();
        DockPanel.SetDock(Banners, Dock.Top);
        layout.Children.Add(Banners);
        layout.Children.Add(Lines);
        return layout;
    }

    private void ApplyView(ViewSettings view) => Topmost = view.AlwaysOnTop;

    private void ConnectCommands()
    {
        Commands.Connect(ShellCommand.OpenMenu, OpenMenu);
        Commands.Connect(ShellCommand.Quit, Close);
        Commands.Connect(ShellCommand.ShowShortcuts, ShowShortcuts);
        Commands.Connect(ShellCommand.TextLarger, () => ChangeTextSize(TextSizeSteps.Larger));
        Commands.Connect(ShellCommand.TextSmaller, () => ChangeTextSize(TextSizeSteps.Smaller));
    }

    private void OpenMenu()
    {
        var menu = new MenuWindow(appearance, Commands, Session) { Owner = this };
        menu.ShowDialog();
        if (menu.Requested is { } command)
        {
            Commands.Invoke(command);
        }
    }

    private void ShowShortcuts()
    {
        var shortcuts = new ShortcutsWindow(Commands, Session) { Owner = this };
        shortcuts.ShowDialog();
        if (shortcuts.QuitRequested)
        {
            Commands.Invoke(ShellCommand.Quit);
        }
    }

    private void ChangeTextSize(Func<int, int> step)
    {
        var percent = step(appearance.Shown.TextSizePercent);
        if (percent != appearance.Shown.TextSizePercent)
        {
            appearance.Apply(appearance.Shown with { TextSizePercent = percent });
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt)
        {
            e.Handled = true;
            return;
        }

        e.Handled = HandleShortcut(e.Key, Keyboard.Modifiers, e.IsRepeat);
    }

    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            DragMove();
        }
    }
}
