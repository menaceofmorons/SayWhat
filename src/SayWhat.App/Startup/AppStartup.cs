using System.Globalization;
using System.IO;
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
        var settingsExisted = File.Exists(locations.SettingsFile);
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
        catch (Exception exception)
        {
            ReportSettingsFailure(exception, settingsExisted);
            return null;
        }

        var diagnostics = new DiagnosticsLog(
            settings.General.SayWhatLogFolder,
            CleanUpAge(settings.Thresholds.DiagnosticsCleanUpAgeDays),
            clock);
        diagnostics.DeleteExpiredFiles();
        if (!TryCreateModelFolder(settings.General.ModelFolder, diagnostics))
        {
            return null;
        }

        var state = OpenState(diagnostics);
        if (state is null)
        {
            return null;
        }

        diagnostics.Flush();
        return new StartedServices(settings, settingsService, diagnostics, state);
    }

    public bool TryOpenWindow(UnhandledExceptions handlers, Action open)
    {
        if (handlers.TryOpenWindow(open))
        {
            return true;
        }

        ShowError(Strings.StartupFailed, Strings.StartupPartMainWindow);
        return false;
    }

    private static TimeSpan CleanUpAge(int days) => TimeSpan.FromDays(Math.Min(days, TimeSpan.MaxValue.Days));

    private bool TryCreateModelFolder(string folder, DiagnosticsLog diagnostics)
    {
        try
        {
            Directory.CreateDirectory(folder);
            return true;
        }
        catch (Exception exception)
        {
            Record(diagnostics, "ModelFolder", exception);
            ShowError(Strings.StartupFailedWithPath, Strings.StartupPartModelFolder, folder);
            return false;
        }
    }

    private void ReportSettingsFailure(Exception exception, bool settingsExisted)
    {
        var diagnostics = new DiagnosticsLog(locations.DefaultLogFolder, TimeSpan.Zero, clock);
        Record(diagnostics, nameof(SettingsService), exception);

        if (exception is IOException or UnauthorizedAccessException)
        {
            var message = settingsExisted ? Strings.StartupSettingsNotOpened : Strings.StartupSettingsNotCreated;
            ShowError(message, locations.SettingsFile);
        }
        else
        {
            ShowError(Strings.StartupFailedWithPath, Strings.StartupPartSettings, locations.SettingsFile);
        }
    }

    private static void Record(DiagnosticsLog diagnostics, string component, Exception exception)
    {
        diagnostics.RecordError(component, exception.GetType().Name);
        diagnostics.Flush();
    }

    private StateDatabase? OpenState(DiagnosticsLog diagnostics)
    {
        try
        {
            return StateDatabase.Open(locations.StateDatabase);
        }
        catch (Exception exception)
        {
            Record(diagnostics, nameof(StateDatabase), exception);
            ShowError(Strings.StartupStateDatabaseNotOpened, locations.StateDatabase);
            return null;
        }
    }

    private void ShowInvalidSettings(SettingsException exception) =>
        ShowError(
            Strings.InvalidSettingsMessage,
            exception.Line,
            exception.Field ?? Strings.SettingsWholeFileField,
            locations.SettingsFile);

    private void ShowError(string format, params object[] values) =>
        dialog.ShowError(Strings.MainWindowTitle, string.Format(CultureInfo.CurrentCulture, format, values));
}
