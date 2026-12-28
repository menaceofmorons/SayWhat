using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using SayWhat.App.Startup;
using SayWhat.Core.Settings;
using SayWhat.Platform.Windows.LogIngest;
using SayWhat.Platform.Windows.Storage;

namespace SayWhat.App.Tests;

public sealed class AppStartupTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("saywhat-startup-").FullName;
    private readonly RecordingDialog dialog = new();
    private readonly SteppingClock clock = new();
    private readonly WindowsDataLocations locations;
    private readonly AppStartup startup;

    public AppStartupTests()
    {
        var localData = Path.Combine(root, "Local");
        var documents = Path.Combine(root, "Documents");
        locations = new WindowsDataLocations(() => localData, () => documents);
        startup = new AppStartup(
            locations,
            new WindowsEveLogFolder(() => documents),
            new FixedLanguage(),
            dialog,
            clock);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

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
    public void DamagedStateDatabase_IsRecordedAndStartUpContinues()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(locations.StateDatabase)!);
        File.WriteAllText(locations.StateDatabase, new string('x', 4096));

        var started = startup.Start();

        Assert.NotNull(started);
        Assert.Null(started.State);
        Assert.Contains("StateDatabase: SqliteException", File.ReadAllText(started.Diagnostics.FilePath));
    }

    [Fact]
    public void UnhandledException_RecordsComponentAndTypeOnly()
    {
        var diagnostics = startup.Start()!.Diagnostics;
        using var handlers = new UnhandledExceptions(Dispatcher.CurrentDispatcher, diagnostics);

        handlers.Record(new AggregateException(Thrown()));

        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains($"{nameof(AppStartupTests)}: InvalidOperationException", text);
        Assert.DoesNotContain("secret text", text);
    }

    [Fact]
    public void UnhandledDispatcherException_IsRecordedAndTheDispatcherKeepsRunning()
    {
        var diagnostics = startup.Start()!.Diagnostics;

        var ranAfterwards = OnStaThread(() =>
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
        var text = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains("InvalidOperationException", text);
        Assert.DoesNotContain("secret text", text);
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

    private static T OnStaThread<T>(Func<T> action)
    {
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    private string[] DiagnosticsFiles() =>
        Directory.GetFiles(locations.DefaultLogFolder, "SayWhat_Diagnostics_*");

    private sealed class RecordingDialog : IStartupDialog
    {
        public List<(string Title, string Message)> Errors { get; } = [];

        public void ShowError(string title, string message) => Errors.Add((title, message));
    }

    private sealed class FixedLanguage : IDisplayLanguage
    {
        public string Name => "en-GB";
    }

    private sealed class SteppingClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => now += by;

        public override DateTimeOffset GetUtcNow() => now;
    }
}
