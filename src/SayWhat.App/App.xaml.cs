using System.Windows;
using SayWhat.App.Session;
using SayWhat.App.Startup;
using SayWhat.App.Theme;
using SayWhat.Core.Diagnostics;
using SayWhat.Platform.Windows.LogIngest;
using SayWhat.Platform.Windows.Settings;
using SayWhat.Platform.Windows.Storage;
using SayWhat.Platform.Windows.Windowing;

namespace SayWhat.App;

public partial class App : System.Windows.Application
{
    private UnhandledExceptions? unhandledExceptions;
    private DiagnosticsLog? diagnostics;
    private SessionWiring? session;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var startup = new AppStartup(
            new WindowsDataLocations(),
            new WindowsEveLogFolder(),
            new WindowsDisplayLanguage(),
            new MessageBoxStartupDialog());
        var started = startup.Start();
        if (started is null)
        {
            Shutdown(1);
            return;
        }

        diagnostics = started.Diagnostics;
        unhandledExceptions = new UnhandledExceptions(Dispatcher, started.Diagnostics);
        if (!startup.TryOpenWindow(unhandledExceptions, () => OpenMainWindow(started)))
        {
            Shutdown(1);
        }
    }

    private void OpenMainWindow(StartedServices started)
    {
        var window = MainWindowComposition
            .Create(started, Resources, WindowsThemeReader.UsesLightTheme, new WindowsMonitorList());
        if (started.State is { } state)
        {
            var parts = SessionParts.Create(started.Settings, state, started.Diagnostics);
            session = SessionWiring.Attach(window, started.Settings, started.Diagnostics, parts);
        }

        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (session is { } running)
        {
            Task.Run(() => running.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }

        unhandledExceptions?.Dispose();
        diagnostics?.Flush();
        base.OnExit(e);
    }
}
