using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SayWhat.App.Resources;
using SayWhat.Core.Sessions;

namespace SayWhat.App.Shell;

public sealed class ShownSession
{
    public event Action? Changed;

    public string? PilotAndChannel { get; private set; }

    public string WindowTitle { get; private set; } = Strings.MainWindowTitle;

    public void Show(SessionInfo? session)
    {
        PilotAndChannel = session is null ? null : Format(Strings.PilotAndChannel, session);
        WindowTitle = session is null ? Strings.MainWindowTitle : Format(Strings.MainWindowTitleWithSession, session);
        Changed?.Invoke();
    }

    public void ShowIn(TextBlock line, System.Windows.Window window)
    {
        void Update()
        {
            line.Text = PilotAndChannel ?? string.Empty;
            line.Visibility = PilotAndChannel is null ? Visibility.Collapsed : Visibility.Visible;
        }

        Update();
        Changed += Update;
        window.Closed += (_, _) => Changed -= Update;
    }

    private static string Format(string format, SessionInfo session) =>
        string.Format(CultureInfo.CurrentCulture, format, session.Pilot, session.ChannelName);
}
