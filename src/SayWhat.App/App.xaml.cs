using System.Windows;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var started = new AppStartup(
            new WindowsDataLocations(),
            new WindowsEveLogFolder(),
            new WindowsDisplayLanguage(),
            new MessageBoxStartupDialog()).Start();
        if (started is null)
        {
            Shutdown(1);
            return;
        }

        diagnostics = started.Diagnostics;
        unhandledExceptions = new UnhandledExceptions(Dispatcher, started.Diagnostics);
        if (!unhandledExceptions.TryOpenWindow(() => OpenMainWindow(started)))
        {
            Shutdown(1);
        }
    }

    private void OpenMainWindow(StartedServices started) =>
        MainWindowComposition
            .Create(started, Resources, WindowsThemeReader.UsesLightTheme, new WindowsMonitorList())
            .Show();

    protected override void OnExit(ExitEventArgs e)
    {
        unhandledExceptions?.Dispose();
        diagnostics?.Flush();
        base.OnExit(e);
    }
}
