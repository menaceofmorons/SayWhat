using System.Reflection;
using System.Windows.Threading;
using SayWhat.App.PilotPicker;
using SayWhat.App.Shell;
using SayWhat.App.Startup;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.LogIngest;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Sessions;
using SayWhat.Core.Settings;
using SayWhat.Engines;

namespace SayWhat.App.Session;

public sealed class SessionWiring : IAsyncDisposable
{
    private readonly MainWindow window;
    private readonly SessionManager manager;
    private readonly ModelServices models;
    private readonly DiagnosticsLog diagnostics;
    private Task commands = Task.CompletedTask;

    private SessionWiring(MainWindow window, SessionManager manager, ModelServices models, DiagnosticsLog diagnostics)
    {
        this.window = window;
        this.manager = manager;
        this.models = models;
        this.diagnostics = diagnostics;
        manager.LineChanged += window.Lines.Post;
        manager.SessionStarted += Show;
        manager.SessionEnded += Clear;
        ConnectBanners();
        ConnectCommands();
    }

    public Task LastCommand => commands;

    public static SessionWiring Attach(
        MainWindow window,
        AppSettings settings,
        DiagnosticsLog diagnostics,
        SessionParts parts)
    {
        var models = parts.Models;
        var manager = new SessionManager(new SessionServices(
            () => settings,
            parts.LockProbe,
            parts.Engines,
            models.ReferenceData,
            new ReferenceDatabase(models.Folder.ReferenceDatabasePath),
            models.Downloads,
            parts.CreateDetector,
            diagnostics,
            Version(),
            WatcherOptions: parts.WatcherOptions));
        var wiring = new SessionWiring(window, manager, models, diagnostics);
        models.Start();
        return wiring;
    }

    public async ValueTask DisposeAsync()
    {
        await commands.ConfigureAwait(false);
        await manager.DisposeAsync().ConfigureAwait(false);
        await models.DisposeAsync().ConfigureAwait(false);
    }

    private static string Version() =>
        typeof(SessionWiring).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion
            .Split('+')[0];

    private void ConnectBanners()
    {
        manager.TranslationStateChanged += state => OnInterface(() => window.Banners.ShowMissing(state.Missing));
        manager.BannerRaised += banner =>
        {
            if (banner.Kind == BannerKind.UnreadableLines)
            {
                OnInterface(window.Banners.ShowUnreadableLines);
            }
        };

        models.Downloads.Progressed += progress => OnInterface(() => window.Banners.ShowDownload(progress));
        models.Downloads.Completed += EndDownload;
        models.Downloads.Failed += EndDownload;
        models.Downloads.LowDiskChanged += lowDisk => OnInterface(() => window.Banners.ShowLowDisk(lowDisk));

        window.Banners.ShowMissing(manager.Translation.Missing);
        window.Banners.ShowLowDisk(manager.LowDisk);
    }

    private void EndDownload(DownloadResult result) =>
        OnInterface(() => window.Banners.EndDownload(result.ItemId));

    private void OnInterface(Action update) => window.Dispatcher.BeginInvoke(DispatcherPriority.Background, update);

    private void ConnectCommands()
    {
        window.Commands.Connect(ShellCommand.SelectPilot, SelectPilot);
        window.Commands.Connect(
            ShellCommand.SwitchTranslation,
            () => InBackground(() => manager.SetTranslation(!manager.Translation.Enabled)));
        window.Commands.Connect(ShellCommand.JumpToLatest, window.Lines.JumpToLatest);
        window.Commands.Connect(ShellCommand.CopyLines, window.Lines.CopySelected);
        window.Commands.Connect(ShellCommand.RetryDownloads, () => InBackground(manager.RetryDownloads));
    }

    private void SelectPilot()
    {
        var picker = new PilotPickerWindow(manager.ListLivePilots) { Owner = window };
        picker.ShowDialog();
        if (picker.Selected is { } channel)
        {
            InBackground(() => Select(channel));
        }
    }

    private void Select(LiveChannel channel)
    {
        OnInterface(window.Banners.ClearSessionNotStarted);
        if (!manager.SelectChannel(channel))
        {
            OnInterface(() => window.Banners.ShowSessionNotStarted(channel.ChannelName));
        }
    }

    private void Show(SessionInfo session) => window.Dispatcher.BeginInvoke(() => window.Session.Show(session));

    private void Clear(SessionInfo ended)
    {
        window.Lines.Clear();
        OnInterface(window.Banners.ClearUnreadableLines);
        window.Dispatcher.BeginInvoke(() => window.Session.Show(null));
    }

    private void InBackground(Action command) =>
        commands = commands.ContinueWith(
            _ => Attempt(command),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

    private void Attempt(Action command)
    {
        try
        {
            command();
        }
        catch (Exception exception)
        {
            diagnostics.RecordError(nameof(SessionWiring), exception.GetType().Name);
        }
    }
}
