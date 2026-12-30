using System.IO;
using System.Windows.Threading;
using SayWhat.App.Resources;
using SayWhat.App.Startup;
using SayWhat.Core.Settings;
using SayWhat.Platform.Windows.LogIngest;
using SayWhat.Platform.Windows.Storage;

namespace SayWhat.App.Tests;

public sealed class AppStartupTests : StartupFixture
{
    [Fact]
    public void FirstRun_CreatesSettingsDiagnosticsAndStateDatabase()
    {
        var started = startup.Start();

        Assert.NotNull(started);
        Assert.NotNull(started.State);
        Assert.True(File.Exists(locations.SettingsFile));
        Assert.True(File.Exists(locations.StateDatabase));
        Assert.Equal([started.Diagnostics.FilePath], DiagnosticsFiles());
        Assert.Empty(dialog.Errors);
    }

    [Fact]
    public void ValidFile_IsReusedWithTheDatabase()
    {
        var first = startup.Start()!;
        Execute(first, "CREATE TABLE marker (id INTEGER);");
        var settings = File.ReadAllBytes(locations.SettingsFile);
        clock.Advance(TimeSpan.FromMinutes(5));

        var second = startup.Start()!;

        Assert.Equal(settings, File.ReadAllBytes(locations.SettingsFile));
        Execute(second, "SELECT id FROM marker;");
        Assert.Equal(2, DiagnosticsFiles().Length);
    }

    [Fact]
    public void Start_DeletesExpiredDiagnosticsFiles()
    {
        var first = startup.Start()!;
        clock.Advance(TimeSpan.FromDays(first.Settings.Thresholds.DiagnosticsCleanUpAgeDays + 1));

        var second = startup.Start()!;

        Assert.Equal([second.Diagnostics.FilePath], DiagnosticsFiles());
    }

    [Fact]
    public void InvalidFile_ShowsLineAndFieldAndCreatesNothing()
    {
        new SettingsService(locations, new WindowsEveLogFolder(() => root), new FixedLanguage()).LoadOrCreate();
        var lines = File.ReadAllLines(locations.SettingsFile);
        var index = Array.FindIndex(lines, line => line.Contains("\"targetLanguage\""));
        lines[index] = lines[index].Replace("\"en\"", "\"xx\"");
        File.WriteAllLines(locations.SettingsFile, lines);

        var started = startup.Start();

        Assert.Null(started);
        var (title, message) = Assert.Single(dialog.Errors);
        Assert.Equal("SayWhat", title);
        Assert.Contains($"Line: {index + 1}", message);
        Assert.Contains("Field: general.targetLanguage", message);
        Assert.Contains(locations.SettingsFile, message);
        Assert.False(File.Exists(locations.StateDatabase));
        Assert.False(Directory.Exists(locations.DefaultLogFolder));
        Assert.Equal([locations.SettingsFile], Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void DamagedStateDatabase_IsReportedRecordedAndLeftUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(locations.StateDatabase)!);
        File.WriteAllText(locations.StateDatabase, new string('x', 4096));
        var damaged = File.ReadAllBytes(locations.StateDatabase);

        var started = startup.Start();

        Assert.Null(started);
        var (_, message) = Assert.Single(dialog.Errors);
        Assert.Equal(string.Format(Strings.StartupStateDatabaseNotOpened, locations.StateDatabase), message);
        Assert.Contains("StateDatabase: SqliteException", File.ReadAllText(Assert.Single(DiagnosticsFiles())));
        Assert.Equal(damaged, File.ReadAllBytes(locations.StateDatabase));
    }

    [Fact]
    public void UnhandledException_RecordsComponentAndTypeOnly()
    {
        var diagnostics = startup.Start()!.Diagnostics;
        using var handlers = new UnhandledExceptions(Dispatcher.CurrentDispatcher, diagnostics);

        handlers.Record(new AggregateException(Thrown()));
        diagnostics.Flush();

        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains($"{nameof(AppStartupTests)}: InvalidOperationException", text);
        Assert.DoesNotContain("secret text", text);
    }

    [Fact]
    public void FatalException_IsInTheFileAtOnce()
    {
        var diagnostics = startup.Start()!.Diagnostics;
        using var handlers = new UnhandledExceptions(Dispatcher.CurrentDispatcher, diagnostics);

        handlers.RecordFatal(Thrown());

        Assert.Contains("InvalidOperationException", File.ReadAllText(diagnostics.FilePath));
    }

    [Fact]
    public void UnhandledDispatcherException_IsRecordedAndTheDispatcherKeepsRunning()
    {
        var diagnostics = startup.Start()!.Diagnostics;

        var ranAfterwards = StaThread.Run(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var handlers = new UnhandledExceptions(dispatcher, diagnostics);
            var frame = new DispatcherFrame();
            var ran = false;
            dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException("secret text")));
            dispatcher.BeginInvoke(() =>
            {
                ran = true;
                frame.Continue = false;
            });
            Dispatcher.PushFrame(frame);
            dispatcher.InvokeShutdown();
            return ran;
        });

        Assert.True(ranAfterwards);
        diagnostics.Flush();
        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains("InvalidOperationException", text);
        Assert.DoesNotContain("secret text", text);
    }

    [Fact]
    public void FailedWindowBuild_IsInTheFileAndReportsFailure()
    {
        var diagnostics = startup.Start()!.Diagnostics;
        using var handlers = new UnhandledExceptions(Dispatcher.CurrentDispatcher, diagnostics);

        var opened = handlers.TryOpenWindow(() => throw Thrown());

        Assert.False(opened);
        Assert.Contains("InvalidOperationException", File.ReadAllText(diagnostics.FilePath));
    }

    [Fact]
    public void DispatcherExceptionWhileOpeningTheWindow_IsNotSwallowed()
    {
        var diagnostics = startup.Start()!.Diagnostics;

        var opened = StaThread.Run(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var handlers = new UnhandledExceptions(dispatcher, diagnostics);
            var result = handlers.TryOpenWindow(() => dispatcher.Invoke(
                DispatcherPriority.Send,
                new Action(() => throw new InvalidOperationException("secret text"))));
            dispatcher.InvokeShutdown();
            return result;
        });

        Assert.False(opened);
        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains("InvalidOperationException", text);
        Assert.DoesNotContain("secret text", text);
    }

    [Fact]
    public void SettingsErrorWithNoField_TakesItsTextFromTheResourceFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(locations.SettingsFile)!);
        File.WriteAllText(locations.SettingsFile, "[]");

        Assert.Null(startup.Start());

        var (_, message) = Assert.Single(dialog.Errors);
        Assert.Contains($"Field: {Strings.SettingsWholeFileField}", message);
    }

    private static Exception Thrown()
    {
        try
        {
            throw new InvalidOperationException("secret text");
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    private static void Execute(StartedServices services, string sql)
    {
        using var connection = services.State!.Connect();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private string[] DiagnosticsFiles() =>
        Directory.GetFiles(locations.DefaultLogFolder, "SayWhat_Diagnostics_*");
}
