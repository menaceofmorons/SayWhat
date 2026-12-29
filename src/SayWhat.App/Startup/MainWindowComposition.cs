using System.Windows;
using SayWhat.App.Shell;
using SayWhat.Core.Windowing;

namespace SayWhat.App.Startup;

public static class MainWindowComposition
{
    public static MainWindow Create(
        StartedServices started,
        ResourceDictionary resources,
        Func<bool> usesLightTheme,
        IMonitorList monitors)
    {
        var appearance = new ShellAppearance(
            started.Settings,
            started.SettingsService.Save,
            resources,
            usesLightTheme,
            started.Diagnostics);
        var window = new MainWindow(appearance);
        WindowPlacementBinding.Attach(window, new WindowPlacementService(started.State, monitors, started.Diagnostics));
        return window;
    }
}
