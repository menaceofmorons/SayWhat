using System.Windows.Input;

namespace SayWhat.App.Shell;

public sealed record KeyboardShortcut(Key Key, ModifierKeys Modifiers, ShellCommand Command);

public static class KeyboardShortcuts
{
    public static IReadOnlyList<KeyboardShortcut> All { get; } =
    [
        new(Key.M, ModifierKeys.Control, ShellCommand.OpenMenu),
        new(Key.P, ModifierKeys.Control, ShellCommand.SelectPilot),
        new(Key.T, ModifierKeys.Control, ShellCommand.SwitchTranslation),
        new(Key.End, ModifierKeys.Control, ShellCommand.JumpToLatest),
        new(Key.OemPlus, ModifierKeys.Control, ShellCommand.TextLarger),
        new(Key.OemPlus, ModifierKeys.Control | ModifierKeys.Shift, ShellCommand.TextLarger),
        new(Key.Add, ModifierKeys.Control, ShellCommand.TextLarger),
        new(Key.OemMinus, ModifierKeys.Control, ShellCommand.TextSmaller),
        new(Key.Subtract, ModifierKeys.Control, ShellCommand.TextSmaller),
        new(Key.C, ModifierKeys.Control, ShellCommand.CopyLines),
        new(Key.F1, ModifierKeys.None, ShellCommand.ShowShortcuts),
        new(Key.Q, ModifierKeys.Control, ShellCommand.Quit),
    ];

    public static ShellCommand? Find(Key key, ModifierKeys modifiers) =>
        All.FirstOrDefault(shortcut => shortcut.Key == key && shortcut.Modifiers == modifiers)?.Command;
}
