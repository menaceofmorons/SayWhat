using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SayWhat.App.Resources;
using SayWhat.App.Shell;
using SayWhat.Core.Settings;

namespace SayWhat.App.Menu;

public partial class MenuWindow : System.Windows.Window
{
    private readonly ShellAppearance appearance;
    private readonly ShellCommands commands;
    private readonly ViewSettings opened;
    private readonly ShownSession session;
    private bool saved;

    public MenuWindow(ShellAppearance appearance, ShellCommands commands, ShownSession? session = null)
    {
        this.session = session ?? new ShownSession();
        this.appearance = appearance;
        this.commands = commands;
        opened = appearance.Shown;
        ShowShortcuts = ShowShortcutsDialog;
        InitializeComponent();
        FontSize = ShellAppearance.BaseFontSize;
        ApplyText();
        this.session.ShowIn(PilotAndChannelText, this);
        ShowActionButton(SelectPilotButton, ShellCommand.SelectPilot);
        ShowActionButton(RetryDownloadsButton, ShellCommand.RetryDownloads);
        ShowView(opened);
    }

    public ShellCommand? Requested { get; private set; }

    public Func<bool> ShowShortcuts { get; init; }

    public bool HandleShortcut(Key key, ModifierKeys modifiers)
    {
        switch (KeyboardShortcuts.Find(key, modifiers))
        {
            case ShellCommand.Quit:
                Request(ShellCommand.Quit);
                return true;
            case ShellCommand.ShowShortcuts:
                if (ShowShortcuts())
                {
                    Request(ShellCommand.Quit);
                }

                return true;
            default:
                return false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!saved)
        {
            appearance.Preview(opened);
        }

        base.OnClosed(e);
    }

    private void ApplyText()
    {
        Title = Strings.MenuTitle;
        GeneralTab.Header = Strings.MenuTabGeneral;
        AlwaysOnTopCheckBox.Content = Strings.MenuAlwaysOnTop;
        ThemeLabel.Text = Strings.MenuTheme;
        TextSizeLabel.Text = Strings.MenuTextSize;
        SelectPilotButton.Content = Strings.MenuSelectPilot;
        RetryDownloadsButton.Content = Strings.MenuRetryDownloads;
        OkButton.Content = Strings.MenuOk;
        CancelButton.Content = Strings.MenuCancel;
    }

    private void ShowActionButton(System.Windows.Controls.Button button, ShellCommand command) =>
        button.Visibility = commands.IsConnected(command) ? Visibility.Visible : Visibility.Collapsed;

    private void ShowView(ViewSettings view)
    {
        AlwaysOnTopCheckBox.IsChecked = view.AlwaysOnTop;
        AddChoice(ThemeComboBox, Strings.MenuThemeLight, ViewTheme.Light);
        AddChoice(ThemeComboBox, Strings.MenuThemeDark, ViewTheme.Dark);
        AddChoice(ThemeComboBox, Strings.MenuThemeFollowWindows, ViewTheme.FollowWindows);
        ThemeComboBox.SelectedValue = view.Theme;
        foreach (var percent in TextSizeSteps.Percentages.Append(view.TextSizePercent).Distinct().Order())
        {
            AddChoice(TextSizeComboBox, string.Format(CultureInfo.CurrentCulture, Strings.MenuTextSizePercent, percent), percent);
        }

        TextSizeComboBox.SelectedValue = view.TextSizePercent;

        AlwaysOnTopCheckBox.Checked += (_, _) => Preview(shown => shown with { AlwaysOnTop = true });
        AlwaysOnTopCheckBox.Unchecked += (_, _) => Preview(shown => shown with { AlwaysOnTop = false });
        ThemeComboBox.SelectionChanged += (_, _) =>
            Preview(shown => shown with { Theme = (ViewTheme)ThemeComboBox.SelectedValue });
        TextSizeComboBox.SelectionChanged += (_, _) =>
            Preview(shown => shown with { TextSizePercent = (int)TextSizeComboBox.SelectedValue });
    }

    private static void AddChoice(System.Windows.Controls.ComboBox box, string text, object value)
    {
        box.SelectedValuePath = nameof(FrameworkElement.Tag);
        box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
    }

    private void Preview(Func<ViewSettings, ViewSettings> change) => appearance.Preview(change(appearance.Shown));

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        appearance.Save();
        saved = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void SelectPilot_Click(object sender, RoutedEventArgs e) => Request(ShellCommand.SelectPilot);

    private void RetryDownloads_Click(object sender, RoutedEventArgs e) => Request(ShellCommand.RetryDownloads);

    private void Request(ShellCommand command)
    {
        Requested = command;
        Close();
    }

    private bool ShowShortcutsDialog()
    {
        var shortcuts = new ShortcutsWindow(commands, session) { Owner = this };
        shortcuts.ShowDialog();
        return shortcuts.QuitRequested;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e) =>
        e.Handled = HandleShortcut(e.Key, Keyboard.Modifiers);
}
