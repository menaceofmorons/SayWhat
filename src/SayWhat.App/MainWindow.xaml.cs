using System.Windows.Input;
using System.Windows.Interop;
using SayWhat.App.Interop;
using SayWhat.App.Resources;
using SayWhat.App.Shell;
using SayWhat.Core.Settings;

namespace SayWhat.App;

public partial class MainWindow : System.Windows.Window
{
    public MainWindow(ShellAppearance appearance)
    {
        InitializeComponent();
        Title = Strings.MainWindowTitle;
        ApplyView(appearance.Shown);
        appearance.Changed += ApplyView;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowStyleInterop.RemoveMaximizeBox(new WindowInteropHelper(this).Handle);
    }

    private void ApplyView(ViewSettings view) => Topmost = view.AlwaysOnTop;

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey is Key.LeftAlt or Key.RightAlt)
        {
            e.Handled = true;
        }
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
