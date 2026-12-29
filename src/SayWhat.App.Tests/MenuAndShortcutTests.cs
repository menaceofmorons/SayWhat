using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SayWhat.App.Menu;
using SayWhat.App.Resources;
using SayWhat.App.Shell;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Settings;

namespace SayWhat.App.Tests;

public sealed class MenuAndShortcutTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("saywhat-menu-").FullName;
    private readonly List<AppSettings> saved = [];

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData(Key.M, ModifierKeys.Control, ShellCommand.OpenMenu)]
    [InlineData(Key.Q, ModifierKeys.Control, ShellCommand.Quit)]
    [InlineData(Key.P, ModifierKeys.Control, ShellCommand.SelectPilot)]
    [InlineData(Key.T, ModifierKeys.Control, ShellCommand.SwitchTranslation)]
    [InlineData(Key.End, ModifierKeys.Control, ShellCommand.JumpToLatest)]
    [InlineData(Key.OemPlus, ModifierKeys.Control, ShellCommand.TextLarger)]
    [InlineData(Key.OemPlus, ModifierKeys.Control | ModifierKeys.Shift, ShellCommand.TextLarger)]
    [InlineData(Key.Add, ModifierKeys.Control, ShellCommand.TextLarger)]
    [InlineData(Key.OemMinus, ModifierKeys.Control, ShellCommand.TextSmaller)]
    [InlineData(Key.Subtract, ModifierKeys.Control, ShellCommand.TextSmaller)]
    [InlineData(Key.C, ModifierKeys.Control, ShellCommand.CopyLines)]
    [InlineData(Key.F1, ModifierKeys.None, ShellCommand.ShowShortcuts)]
    public void Gesture_MapsToItsCommand(Key key, ModifierKeys modifiers, ShellCommand command) =>
        Assert.Equal(command, KeyboardShortcuts.Find(key, modifiers));

    [Theory]
    [InlineData(Key.M, ModifierKeys.None)]
    [InlineData(Key.M, ModifierKeys.Control | ModifierKeys.Alt)]
    [InlineData(Key.B, ModifierKeys.Control)]
    [InlineData(Key.F1, ModifierKeys.Control)]
    public void OtherGesture_MapsToNothing(Key key, ModifierKeys modifiers) =>
        Assert.Null(KeyboardShortcuts.Find(key, modifiers));

    [Theory]
    [InlineData(Key.P, ShellCommand.SelectPilot)]
    [InlineData(Key.T, ShellCommand.SwitchTranslation)]
    [InlineData(Key.End, ShellCommand.JumpToLatest)]
    [InlineData(Key.C, ShellCommand.CopyLines)]
    public void LaterCommand_PassesTheKeyThroughUntilConnected(Key key, ShellCommand command)
    {
        var (before, after, runs) = StaThread.Run(() =>
        {
            var window = new MainWindow(Appearance());
            var count = 0;
            var unconnected = window.HandleShortcut(key, ModifierKeys.Control);
            window.Commands.Connect(command, () => count++);
            return (unconnected, window.HandleShortcut(key, ModifierKeys.Control), count);
        });

        Assert.False(before);
        Assert.True(after);
        Assert.Equal(1, runs);
    }

    [Theory]
    [InlineData(Key.OemPlus, 123)]
    [InlineData(Key.OemMinus, 85)]
    public void TextSizeShortcut_AppliesAndSavesTheNextStep(Key key, int percent)
    {
        var handled = StaThread.Run(() => new MainWindow(Appearance()).HandleShortcut(key, ModifierKeys.Control));

        Assert.True(handled);
        Assert.Equal(percent, Assert.Single(saved).View.TextSizePercent);
    }

    [Fact]
    public void QuitShortcut_ClosesTheWindow()
    {
        var closed = StaThread.Run(() =>
        {
            var window = new MainWindow(Appearance());
            var wasClosed = false;
            window.Closed += (_, _) => wasClosed = true;
            window.HandleShortcut(Key.Q, ModifierKeys.Control);
            return wasClosed;
        });

        Assert.True(closed);
    }

    [Fact]
    public void Application_RegistersNoSystemWideHotkeyOrHook()
    {
        var imports = typeof(MainWindow).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Select(method => method.GetCustomAttribute<DllImportAttribute>()?.EntryPoint ?? method.Name);

        Assert.DoesNotContain(imports, name => name.StartsWith("RegisterHotKey", StringComparison.Ordinal)
            || name.StartsWith("SetWindowsHook", StringComparison.Ordinal));
    }

    [Fact]
    public void Menu_HasTheGeneralTabAloneWithTheCurrentView()
    {
        var menu = StaThread.Run(() =>
        {
            var window = new MenuWindow(Appearance(), new ShellCommands());
            var tabs = (TabControl)Named<TabItem>(window, "GeneralTab").Parent;
            return (
                tabs: tabs.Items.Count,
                header: (string)Named<TabItem>(window, "GeneralTab").Header,
                themes: Texts(Named<ComboBox>(window, "ThemeComboBox")),
                sizes: Texts(Named<ComboBox>(window, "TextSizeComboBox")),
                theme: (ViewTheme)Named<ComboBox>(window, "ThemeComboBox").SelectedValue,
                size: (int)Named<ComboBox>(window, "TextSizeComboBox").SelectedValue,
                onTop: Named<CheckBox>(window, "AlwaysOnTopCheckBox").IsChecked);
        });

        Assert.Equal(1, menu.tabs);
        Assert.Equal(Strings.MenuTabGeneral, menu.header);
        Assert.Equal(["Light", "Dark", "Follow Windows"], menu.themes);
        Assert.Equal(["69 %", "85 %", "100 %", "123 %"], menu.sizes);
        Assert.Equal(ViewTheme.Dark, menu.theme);
        Assert.Equal(100, menu.size);
        Assert.False(menu.onTop);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void MenuAction_IsShownOnlyOnceItsCommandIsConnected(bool pilot, bool retry)
    {
        var (pilotShown, retryShown) = StaThread.Run(() =>
        {
            var window = new MenuWindow(Appearance(), Commands(pilot, retry));
            return (
                Named<Button>(window, "SelectPilotButton").Visibility,
                Named<Button>(window, "RetryDownloadsButton").Visibility);
        });

        Assert.Equal(pilot ? Visibility.Visible : Visibility.Collapsed, pilotShown);
        Assert.Equal(retry ? Visibility.Visible : Visibility.Collapsed, retryShown);
    }

    [Theory]
    [InlineData("SelectPilotButton", ShellCommand.SelectPilot)]
    [InlineData("RetryDownloadsButton", ShellCommand.RetryDownloads)]
    public void MenuAction_RequestsItsCommandAndClosesTheMenu(string button, ShellCommand command)
    {
        var (requested, closed) = StaThread.Run(() =>
        {
            var window = new MenuWindow(Appearance(), Commands(pilot: true, retry: true));
            var wasClosed = false;
            window.Closed += (_, _) => wasClosed = true;
            Click(Named<Button>(window, button));
            return (window.Requested, wasClosed);
        });

        Assert.Equal(command, requested);
        Assert.True(closed);
    }

    [Theory]
    [InlineData("OkButton", true)]
    [InlineData("CancelButton", false)]
    public void MenuChanges_ArePreviewedThenSavedOrPutBack(string button, bool keeps)
    {
        var initial = new ViewSettings(ViewTheme.Dark, 100, AlwaysOnTop: false);
        var changed = new ViewSettings(ViewTheme.Light, 123, AlwaysOnTop: true);
        var (previewed, final, savedWhilePreviewing) = StaThread.Run(() =>
        {
            var appearance = Appearance();
            var window = new MenuWindow(appearance, new ShellCommands());
            Named<CheckBox>(window, "AlwaysOnTopCheckBox").IsChecked = true;
            Named<ComboBox>(window, "ThemeComboBox").SelectedValue = ViewTheme.Light;
            Named<ComboBox>(window, "TextSizeComboBox").SelectedValue = 123;
            var preview = appearance.Shown;
            var count = saved.Count;
            Click(Named<Button>(window, button));
            return (preview, appearance.Shown, count);
        });

        Assert.Equal(changed, previewed);
        Assert.Equal(0, savedWhilePreviewing);
        Assert.Equal(keeps ? changed : initial, final);
        Assert.Equal(keeps ? [changed] : [], saved.Select(settings => settings.View));
    }

    [Fact]
    public void ShortcutList_ShowsConnectedCommandsOnly()
    {
        var (atStart, connected) = StaThread.Run(() =>
        {
            var window = new MainWindow(Appearance());
            var before = ShortcutsWindow.EntriesFor(window.Commands).Select(entry => entry.Keys).ToArray();
            window.Commands.Connect(ShellCommand.SelectPilot, () => { });
            window.Commands.Connect(ShellCommand.SwitchTranslation, () => { });
            window.Commands.Connect(ShellCommand.JumpToLatest, () => { });
            window.Commands.Connect(ShellCommand.CopyLines, () => { });
            new ShortcutsWindow(window.Commands).Close();
            return (before, ShortcutsWindow.EntriesFor(window.Commands).Select(entry => entry.Keys).ToArray());
        });

        Assert.Equal(["Ctrl+M", "Ctrl+Plus", "Ctrl+Minus", "Ctrl+Q"], atStart);
        Assert.Equal(
            ["Ctrl+M", "Ctrl+P", "Ctrl+T", "Ctrl+End", "Ctrl+Plus", "Ctrl+Minus", "Ctrl+C", "Ctrl+Q"],
            connected);
    }

    [Fact]
    public void HelpCommand_StaysConnectedWhileLeftOffTheList()
    {
        var connected = StaThread.Run(() =>
            new MainWindow(Appearance()).Commands.IsConnected(ShellCommand.ShowShortcuts));

        Assert.True(connected);
    }

    [Theory]
    [InlineData(69)]
    [InlineData(123)]
    public void MenuAndShortcutWindow_KeepTheirNormalTextSize(int percent)
    {
        var sizes = StaThread.Run(() =>
        {
            var resources = new ResourceDictionary();
            var appearance = Appearance(percent, resources: resources);
            var menu = new MenuWindow(appearance, new ShellCommands());
            var shortcuts = new ShortcutsWindow(new ShellCommands());
            menu.Resources.MergedDictionaries.Add(resources);
            shortcuts.Resources.MergedDictionaries.Add(resources);
            double[] opened =
            [
                menu.FontSize,
                Named<TextBlock>(menu, "ThemeLabel").FontSize,
                shortcuts.FontSize,
                Named<ItemsControl>(shortcuts, "Entries").FontSize,
            ];
            Named<ComboBox>(menu, "TextSizeComboBox").SelectedValue = 85;
            return (opened, changed: new[] { menu.FontSize, Named<TextBlock>(menu, "ThemeLabel").FontSize });
        });

        Assert.All(sizes.opened, size => Assert.Equal(ShellAppearance.BaseFontSize, size));
        Assert.All(sizes.changed, size => Assert.Equal(ShellAppearance.BaseFontSize, size));
    }

    [Theory]
    [InlineData(Key.OemPlus, 123)]
    [InlineData(Key.OemMinus, 69)]
    public void TextSizeShortcut_DoesNothingPastTheEndStep(Key key, int percent)
    {
        var (handled, changes) = StaThread.Run(() =>
        {
            var appearance = Appearance(percent);
            var window = new MainWindow(appearance);
            var count = 0;
            appearance.Changed += _ => count++;
            return (window.HandleShortcut(key, ModifierKeys.Control), count);
        });

        Assert.True(handled);
        Assert.Equal(0, changes);
        Assert.Empty(saved);
    }

    [Theory]
    [InlineData("CancelButton")]
    [InlineData("SelectPilotButton")]
    [InlineData("RetryDownloadsButton")]
    [InlineData(null)]
    public void MenuClosedWithoutOk_PutsBackTheViewItOpenedWithAfterAFailedSave(string? button)
    {
        var unsaved = new ViewSettings(ViewTheme.Light, 85, AlwaysOnTop: true);
        var (opened, final) = StaThread.Run(() =>
        {
            var appearance = Appearance(save: _ => throw new IOException());
            appearance.Apply(unsaved);
            var window = new MenuWindow(appearance, Commands(pilot: true, retry: true));
            Named<ComboBox>(window, "ThemeComboBox").SelectedValue = ViewTheme.Dark;
            var before = appearance.Shown;
            if (button is null)
            {
                window.Close();
            }
            else
            {
                Click(Named<Button>(window, button));
            }

            return (before, appearance.Shown);
        });

        Assert.NotEqual(unsaved, opened);
        Assert.Equal(unsaved, final);
    }

    [Fact]
    public void MenuQuitShortcut_ClosesTheMenuAndRequestsQuit()
    {
        var (handled, requested, closed) = StaThread.Run(() =>
        {
            var window = new MenuWindow(Appearance(), new ShellCommands());
            var wasClosed = false;
            window.Closed += (_, _) => wasClosed = true;
            return (window.HandleShortcut(Key.Q, ModifierKeys.Control), window.Requested, wasClosed);
        });

        Assert.True(handled);
        Assert.Equal(ShellCommand.Quit, requested);
        Assert.True(closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MenuHelpShortcut_ShowsTheListAndPassesItsQuitOn(bool quit)
    {
        var (handled, shown, requested, closed) = StaThread.Run(() =>
        {
            var count = 0;
            var window = new MenuWindow(Appearance(), new ShellCommands())
            {
                ShowShortcuts = () =>
                {
                    count++;
                    return quit;
                },
            };
            var wasClosed = false;
            window.Closed += (_, _) => wasClosed = true;
            return (window.HandleShortcut(Key.F1, ModifierKeys.None), count, window.Requested, wasClosed);
        });

        Assert.True(handled);
        Assert.Equal(1, shown);
        Assert.Equal(quit ? ShellCommand.Quit : null, requested);
        Assert.Equal(quit, closed);
    }

    [Theory]
    [InlineData(Key.Q, ModifierKeys.Control, true)]
    [InlineData(Key.Q, ModifierKeys.None, false)]
    [InlineData(Key.M, ModifierKeys.Control, false)]
    public void ShortcutWindow_HandlesTheQuitShortcutAlone(Key key, ModifierKeys modifiers, bool quits)
    {
        var (handled, requested, closed) = StaThread.Run(() =>
        {
            var window = new ShortcutsWindow(new ShellCommands());
            var wasClosed = false;
            window.Closed += (_, _) => wasClosed = true;
            return (window.HandleShortcut(key, modifiers), window.QuitRequested, wasClosed);
        });

        Assert.Equal(quits, handled);
        Assert.Equal(quits, requested);
        Assert.Equal(quits, closed);
    }

    [Fact]
    public void Menu_ListsATextSizeOutsideTheStepsAsAnExtraChoice()
    {
        var (sizes, size) = StaThread.Run(() =>
        {
            var box = Named<ComboBox>(new MenuWindow(Appearance(90), new ShellCommands()), "TextSizeComboBox");
            return (Texts(box), (int)box.SelectedValue);
        });

        Assert.Equal(["69 %", "85 %", "90 %", "100 %", "123 %"], sizes);
        Assert.Equal(90, size);
    }

    [Fact]
    public void MenuOk_KeepsTheChangesWhenTheSaveFails()
    {
        var (shownTheme, savedTheme, closed) = StaThread.Run(() =>
        {
            var appearance = Appearance(save: _ => throw new IOException());
            var window = new MenuWindow(appearance, new ShellCommands());
            var wasClosed = false;
            window.Closed += (_, _) => wasClosed = true;
            Named<ComboBox>(window, "ThemeComboBox").SelectedValue = ViewTheme.Light;
            Click(Named<Button>(window, "OkButton"));
            return (appearance.Shown.Theme, appearance.Saved.Theme, wasClosed);
        });

        Assert.Equal(ViewTheme.Light, shownTheme);
        Assert.Equal(ViewTheme.Dark, savedTheme);
        Assert.True(closed);
    }

    private static ShellCommands Commands(bool pilot, bool retry)
    {
        var commands = new ShellCommands();
        if (pilot)
        {
            commands.Connect(ShellCommand.SelectPilot, () => { });
        }

        if (retry)
        {
            commands.Connect(ShellCommand.RetryDownloads, () => { });
        }

        return commands;
    }

    private static T Named<T>(FrameworkElement window, string name) => (T)window.FindName(name);

    private static string[] Texts(ComboBox box) => [.. box.Items.Cast<ComboBoxItem>().Select(item => (string)item.Content)];

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private ShellAppearance Appearance(
        int textSizePercent = SettingsDefaults.TextSizePercent,
        Action<AppSettings>? save = null,
        ResourceDictionary? resources = null)
    {
        var settings = SettingsDefaults.FirstRun("en", root, Path.Combine(root, "logs"), Path.Combine(root, "models"));
        return new(
            settings with { View = settings.View with { TextSizePercent = textSizePercent } },
            save ?? saved.Add,
            resources ?? new ResourceDictionary(),
            () => false,
            new DiagnosticsLog(root, TimeSpan.FromDays(1)));
    }
}
