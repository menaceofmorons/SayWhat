using System.Threading.Channels;
using SayWhat.Core.Downloads;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.Pipeline;
using SayWhat.Core.Routing;
using SayWhat.Core.SessionLogs;

namespace SayWhat.Core.Sessions;

public sealed class SessionManager : IAsyncDisposable
{
    public const string Component = "SessionManager";

    private readonly SessionServices services;
    private readonly LogWatcher watcher;
    private readonly object commands = new();
    private readonly object publishing = new();
    private readonly List<Task> closing = [];
    private readonly Channel<Action> events = Channel.CreateUnbounded<Action>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Task dispatcher;
    private volatile bool translationEnabled;
    private Session? current;
    private bool disposed;

    public SessionManager(SessionServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        this.services = services;
        watcher = new LogWatcher(
            new ConfiguredEveLogFolder(() => services.Settings().General.EveLogFolder),
            services.LockProbe,
            services.WatcherOptions,
            services.Diagnostics);
        services.ReferenceData.ReadinessChanged += OnReadinessChanged;
        services.Downloads.Progressed += OnDownloadProgressed;
        services.Downloads.LowDiskChanged += OnLowDiskChanged;
        dispatcher = Task.Run(DispatchAsync);
    }

    public event Action<LineChange>? LineChanged;

    public event Action<SessionInfo>? SessionStarted;

    public event Action<SessionInfo>? SessionEnded;

    public event Action<TranslationState>? TranslationStateChanged;

    public event Action<Banner>? BannerRaised;

    public event Action<DownloadProgress>? DownloadProgressed;

    public SessionInfo? ActiveSession
    {
        get
        {
            lock (commands)
            {
                return current?.Info;
            }
        }
    }

    public TranslationState Translation => new(translationEnabled, services.ReferenceData.Readiness.Missing);

    public bool LowDisk => services.Downloads.LowDisk;

    public void RetryDownloads() => services.Downloads.ClearLowDisk();

    public IReadOnlyList<LivePilot> ListLivePilots() => watcher.ListLivePilots();

    public bool SelectChannel(LiveChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        lock (commands)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null
                && string.Equals(current.Info.EveLogFilePath, channel.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            EndCurrent();
            return Start(channel);
        }
    }

    public bool SetTranslation(bool enabled)
    {
        lock (commands)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var readiness = services.ReferenceData.Readiness;
            if (enabled && !(readiness.IsReady && TryGiveDetector(current)))
            {
                ReportMissing(readiness.IsReady ? [ReferenceItem.Detector] : readiness.Missing);
                return false;
            }

            translationEnabled = enabled;
            if (current is not null)
            {
                current.Front.TranslationEnabled = enabled;
            }

            Publish(() => TranslationStateChanged, new TranslationState(enabled, readiness.Missing));
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] unfinished;
        lock (commands)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            EndCurrent();
            unfinished = [.. closing];
        }

        await Task.WhenAll(unfinished).ConfigureAwait(false);
        services.ReferenceData.ReadinessChanged -= OnReadinessChanged;
        services.Downloads.Progressed -= OnDownloadProgressed;
        services.Downloads.LowDiskChanged -= OnLowDiskChanged;
        watcher.Dispose();
        events.Writer.TryComplete();
        await dispatcher.ConfigureAwait(false);
    }

    private bool Start(LiveChannel channel)
    {
        var settings = services.Settings();
        var general = settings.General;
        var store = new SessionLineStore();
        SessionLogger? logger = null;
        TranslationQueue? queue = null;
        PipelineFront front;
        try
        {
            logger = new SessionLogger(
                store,
                new SessionLogInfo(
                    general.SayWhatLogFolder,
                    channel.FilePath,
                    channel.ChannelName,
                    channel.Listener,
                    services.SayWhatVersion,
                    general.TargetLanguage),
                services.Diagnostics,
                services.Clock);
            var translations = new TranslationQueue(
                store,
                new RulesEngine(settings.Engines),
                services.Engines,
                settings.Thresholds,
                services.Diagnostics,
                services.Clock);
            queue = translations;
            front = new PipelineFront(
                store,
                new NoDetector(),
                services.Reference,
                general.TargetLanguage,
                translationEnabled,
                pending => translations.Submit(pending),
                services.Clock,
                settings.Thresholds,
                services.Downloads.EstimateDuration,
                general.ShipNameLanguage);
        }
        catch (Exception exception)
        {
            services.Diagnostics.RecordError(Component, exception.GetType().Name, "session start");
            closing.Add(Task.Run(() => AbandonAsync(logger, queue)));
            return false;
        }

        var session = new Session(
            new SessionInfo(channel.Listener, channel.ChannelName, channel.FilePath, logger.FilePath),
            store,
            front,
            queue,
            logger);

        store.Changed += change => OnLineChanged(session, change);
        store.Faulted += Record;
        front.Faulted += Record;
        queue.Faulted += Record;
        queue.DownloadStarted += front.Hold;
        var detectorFailed = translationEnabled
            && services.ReferenceData.Readiness.IsReady
            && !TryGiveDetector(session);

        var ingest = new SessionIngest(
            watcher,
            channel,
            line => front.Submit(line),
            _ => Publish(() => BannerRaised, new Banner(BannerKind.UnreadableLines, [])),
            services.Diagnostics);
        session.Ingest = ingest;
        var failed = false;
        ingest.Faulted += fault =>
        {
            failed = true;
            Record(fault);
        };
        ingest.SessionEnded += () => Task.Run(() => EndIfCurrent(session));

        current = session;
        Publish(() => SessionStarted, session.Info);
        if (detectorFailed)
        {
            ReportMissing([ReferenceItem.Detector]);
        }

        ingest.Start();
        if (failed)
        {
            EndCurrent();
            return false;
        }

        return true;
    }

    private void EndIfCurrent(Session session)
    {
        lock (commands)
        {
            if (current == session)
            {
                EndCurrent();
            }
        }
    }

    private void EndCurrent()
    {
        if (current is not { } session)
        {
            return;
        }

        current = null;
        lock (publishing)
        {
            session.Cleared = true;
            Publish(() => SessionEnded, session.Info);
        }

        session.Ingest?.Dispose();
        closing.RemoveAll(task => task.IsCompleted);
        closing.Add(Task.Run(() => CloseAsync(session)));
    }

    private async Task CloseAsync(Session session)
    {
        await Attempt(() => session.Front.DisposeAsync().AsTask()).ConfigureAwait(false);
        await Attempt(() => Task.FromResult(session.Store.FailPending())).ConfigureAwait(false);
        await Attempt(() => session.Logger.CloseAsync()).ConfigureAwait(false);
        await Attempt(() => session.Queue.DisposeAsync().AsTask()).ConfigureAwait(false);
    }

    private async Task AbandonAsync(SessionLogger? logger, TranslationQueue? queue)
    {
        if (logger is not null)
        {
            await Attempt(() => logger.CloseAsync()).ConfigureAwait(false);
        }

        if (queue is not null)
        {
            await Attempt(() => queue.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
    }

    private async Task Attempt(Func<Task> step)
    {
        try
        {
            await step().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            services.Diagnostics.RecordError(Component, exception.GetType().Name, "session end");
        }
    }

    private bool TryGiveDetector(Session? session)
    {
        if (session is null || session.HasDetector)
        {
            return true;
        }

        try
        {
            var detector = services.CreateDetector();
            if (!detector.IsReady)
            {
                (detector as IDisposable)?.Dispose();
                services.Diagnostics.RecordError(Component, "NotReady", "language detector");
                return false;
            }

            session.Front.UseDetector(detector);
            session.HasDetector = true;
            return true;
        }
        catch (Exception exception)
        {
            services.Diagnostics.RecordError(Component, exception.GetType().Name, "language detector");
            return false;
        }
    }

    private void OnLineChanged(Session session, LineChange change)
    {
        lock (publishing)
        {
            if (!session.Cleared)
            {
                Publish(() => LineChanged, change);
            }
        }
    }

    private void OnReadinessChanged(ReferenceReadiness readiness)
    {
        lock (commands)
        {
            Publish(() => TranslationStateChanged, new TranslationState(translationEnabled, readiness.Missing));
            if (!disposed && translationEnabled && readiness.IsReady && !TryGiveDetector(current))
            {
                ReportMissing([ReferenceItem.Detector]);
            }
        }
    }

    private void ReportMissing(IReadOnlyList<ReferenceItem> missing)
    {
        Publish(() => TranslationStateChanged, new TranslationState(translationEnabled, missing));
        Publish(() => BannerRaised, new Banner(BannerKind.MissingComponents, missing));
    }

    private void OnDownloadProgressed(DownloadProgress progress) => Publish(() => DownloadProgressed, progress);

    private void OnLowDiskChanged(bool lowDisk)
    {
        if (lowDisk)
        {
            Publish(() => BannerRaised, new Banner(BannerKind.LowDisk, []));
        }
    }

    private void Record(SessionFault fault) => services.Diagnostics.RecordError(fault.Component, fault.ExceptionType);

    private void Publish<T>(Func<Action<T>?> handlers, T value) =>
        events.Writer.TryWrite(() =>
        {
            foreach (var handler in Delegate.EnumerateInvocationList(handlers()))
            {
                try
                {
                    handler(value);
                }
                catch (Exception exception)
                {
                    services.Diagnostics.RecordError(Component, exception.GetType().Name, "event handler");
                }
            }
        });

    private async Task DispatchAsync()
    {
        await foreach (var delivery in events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            delivery();
        }
    }

    private sealed class Session(
        SessionInfo info,
        SessionLineStore store,
        PipelineFront front,
        TranslationQueue queue,
        SessionLogger logger)
    {
        public SessionInfo Info { get; } = info;

        public SessionLineStore Store { get; } = store;

        public PipelineFront Front { get; } = front;

        public TranslationQueue Queue { get; } = queue;

        public SessionLogger Logger { get; } = logger;

        public SessionIngest? Ingest { get; set; }

        public bool HasDetector { get; set; }

        public bool Cleared { get; set; }
    }

    private sealed class NoDetector : ILanguageDetector
    {
        public bool IsReady => false;

        public DetectionResult Detect(string text) => throw new InvalidOperationException();
    }
}
