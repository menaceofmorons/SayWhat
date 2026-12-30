using System.Windows;
using System.Windows.Input;
using SayWhat.App.Resources;
using SayWhat.App.Shell;

namespace SayWhat.App.Menu;

public sealed record ShortcutEntry(string Keys, string Action);

public partial class ShortcutsWindow : System.Windows.Window
{
    public ShortcutsWindow(ShellCommands commands, ShownSession? session = null)
    {
        InitializeComponent();
        FontSize = ShellAppearance.BaseFontSize;
        Title = Strings.ShortcutsTitle;
        ShortcutsTab.Header = Strings.ShortcutsTitle;
        CloseButton.Content = Strings.ShortcutsClose;
        Entries.ItemsSource = EntriesFor(commands);
        (session ?? new ShownSession()).ShowIn(PilotAndChannelText, this);
    }

    public bool QuitRequested { get; private set; }

    public static IReadOnlyList<ShortcutEntry> EntriesFor(ShellCommands commands)
    {
        (ShellCommand Command, string Keys, string Action)[] rows =
        [
            (ShellCommand.OpenMenu, Strings.ShortcutKeysMenu, Strings.ShortcutMenu),
            (ShellCommand.SelectPilot, Strings.ShortcutKeysSelectPilot, Strings.ShortcutSelectPilot),
            (ShellCommand.SwitchTranslation, Strings.ShortcutKeysTranslation, Strings.ShortcutTranslation),
            (ShellCommand.JumpToLatest, Strings.ShortcutKeysJumpToLatest, Strings.ShortcutJumpToLatest),
            (ShellCommand.TextLarger, Strings.ShortcutKeysTextLarger, Strings.ShortcutTextLarger),
            (ShellCommand.TextSmaller, Strings.ShortcutKeysTextSmaller, Strings.ShortcutTextSmaller),
            (ShellCommand.CopyLines, Strings.ShortcutKeysCopy, Strings.ShortcutCopy),
            (ShellCommand.Quit, Strings.ShortcutKeysQuit, Strings.ShortcutQuit),
        ];
        return [.. rows.Where(row => commands.IsConnected(row.Command)).Select(row => new ShortcutEntry(row.Keys, row.Action))];
    }

    public bool HandleShortcut(Key key, ModifierKeys modifiers)
    {
        if (KeyboardShortcuts.Find(key, modifiers) != ShellCommand.Quit)
        {
            return false;
        }

        QuitRequested = true;
        Close();
        return true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        e.Handled = HandleShortcut(e.Key, Keyboard.Modifiers);
}
