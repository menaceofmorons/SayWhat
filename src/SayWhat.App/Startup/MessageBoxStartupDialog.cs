using System.Windows;

namespace SayWhat.App.Startup;

public sealed class MessageBoxStartupDialog : IStartupDialog
{
    public void ShowError(string title, string message) =>
        MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Error);
}
