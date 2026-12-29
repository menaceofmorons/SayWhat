using System.Globalization;
using SayWhat.App.Resources;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;

namespace SayWhat.App.Startup;

public sealed class AppStartup(
    IDataLocations locations,
    IEveLogFolder eveLogFolder,
    IDisplayLanguage displayLanguage,
    IStartupDialog dialog,
    TimeProvider? clock = null)
{
    public StartedServices? Start()
    {
        var settingsService = new SettingsService(locations, eveLogFolder, displayLanguage);
        AppSettings settings;
        try
        {
            settings = settingsService.LoadOrCreate();
        }
        catch (SettingsException exception)
        {
            ShowInvalidSettings(exception);
            return null;
        }

        var diagnostics = new DiagnosticsLog(
            settings.General.SayWhatLogFolder,
            CleanUpAge(settings.Thresholds.DiagnosticsCleanUpAgeDays),
            clock);
        diagnostics.DeleteExpiredFiles();

        var state = OpenState(diagnostics);
        diagnostics.Flush();
        return new StartedServices(settings, settingsService, diagnostics, state);
    }

    private static TimeSpan CleanUpAge(int days) => TimeSpan.FromDays(Math.Min(days, TimeSpan.MaxValue.Days));

    private StateDatabase? OpenState(DiagnosticsLog diagnostics)
    {
        try
        {
            return StateDatabase.Open(locations.StateDatabase);
        }
        catch (Exception exception)
        {
            diagnostics.RecordError(nameof(StateDatabase), exception.GetType().Name);
            return null;
        }
    }

    private void ShowInvalidSettings(SettingsException exception) =>
        dialog.ShowError(
            Strings.MainWindowTitle,
            string.Format(
                CultureInfo.CurrentCulture,
                Strings.InvalidSettingsMessage,
                exception.Line,
                exception.Field ?? Strings.SettingsWholeFileField,
                locations.SettingsFile));
}
