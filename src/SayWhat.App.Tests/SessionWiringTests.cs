using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SayWhat.App.Channel;
using SayWhat.App.Menu;
using SayWhat.App.PilotPicker;
using SayWhat.App.Resources;
using SayWhat.App.Session;
using SayWhat.App.Shell;
using SayWhat.App.Startup;
using SayWhat.Core.Downloads;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Engines;
using SayWhat.Engines.Lite;

namespace SayWhat.App.Tests;

[Collection(nameof(ShownWindows))]
public sealed partial class SessionWiringTests : StartupFixture
{
    private const string Rule = "---------------------------------------------------------------";
    private const string Title = "Pilot One · Local - SayWhat";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private int second;

    [Fact]
    public void Launch_HasNoPilotAndConnectsTheSessionCommands() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);

        Assert.Equal(Strings.MainWindowTitle, rig.Window.Title);
        Assert.Null(rig.Window.Session.PilotAndChannel);
        Assert.Empty(rig.Shown);
        ShellCommand[] commands =
        [
            ShellCommand.SelectPilot,
            ShellCommand.SwitchTranslation,
            ShellCommand.JumpToLatest,
            ShellCommand.CopyLines,
            ShellCommand.RetryDownloads,
        ];
        Assert.All(commands, command => Assert.True(rig.Window.Commands.IsConnected(command)));
        var menu = new MenuWindow(rig.Appearance, rig.Window.Commands, rig.Window.Session);
        Assert.Equal(Visibility.Collapsed, PilotLine(menu).Visibility);
        return true;
    });

    [Fact]
    public void SelectedPilot_ReachesTranslatedLinesAndTheSwitchTurnsThemOffAgain() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);

        rig.SelectLocal();
        var menu = new MenuWindow(rig.Appearance, rig.Window.Commands, rig.Window.Session);
        var shortcuts = new ShortcutsWindow(rig.Window.Commands, rig.Window.Session);
        rig.Say("раз");
        Pump(() => rig.Shown.Length == 1);
        rig.Toggle();
        rig.Say("два");
        Pump(() => rig.Shown.Length == 2 && rig.Shown[1].Contains("EN:"));
        rig.Toggle();
        rig.Say("три");
        Pump(() => rig.Shown.Length == 3);

        Assert.Equal(Title, rig.Window.Title);
        Assert.Equal("Pilot One · Local", PilotLine(menu).Text);
        Assert.Equal(Visibility.Visible, PilotLine(menu).Visibility);
        Assert.Equal("Pilot One · Local", PilotLine(shortcuts).Text);
        Assert.Equal(
            ["[10:00:01] Other > раз", "[10:00:02] Other > RU EN:два", "[10:00:03] Other > три"],
            rig.Shown);
        return true;
    });

    [Fact]
    public void HeldTranslationKey_SwitchesOnce() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        rig.SelectLocal();

        rig.Window.HandleShortcut(Key.T, ModifierKeys.Control);
        for (var repeat = 0; repeat < 3; repeat++)
        {
            Assert.True(rig.Window.HandleShortcut(Key.T, ModifierKeys.Control, repeated: true));
        }

        Pump(() => rig.Wiring.LastCommand.IsCompleted);
        rig.Say("два");
        Pump(() => rig.Shown.Length == 1 && rig.Shown[0].Contains("EN:"));
        return true;
    });

    [Fact]
    public void ClientClose_ClearsTheViewAndTitle() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        rig.SelectLocal();
        var shortcuts = new ShortcutsWindow(rig.Window.Commands, rig.Window.Session);
        rig.Say("раз");
        Pump(() => rig.Shown.Length == 1);

        rig.Logs.Release(rig.LocalLog);
        Pump(() => rig.Window.Title == Strings.MainWindowTitle && rig.Shown.Length == 0);

        Assert.Null(rig.Window.Session.PilotAndChannel);
        Assert.Equal(Visibility.Collapsed, PilotLine(shortcuts).Visibility);
        return true;
    });

    [Fact]
    public void LoadingModel_LeavesTheWindowResponsive() => StaThread.Run(() =>
    {
        using var loading = new ManualResetEventSlim();
        using var loaded = new ManualResetEventSlim();
        using var rig = new Rig(this, detector: () =>
        {
            loading.Set();
            loaded.Wait(Patience);
            return new StandInDetector();
        });
        rig.SelectLocal();

        rig.Window.HandleShortcut(Key.T, ModifierKeys.Control);
        Pump(() => loading.IsSet);
        var ran = false;
        rig.Window.Dispatcher.BeginInvoke(() => ran = true);
        Pump(() => ran);

        Assert.False(rig.Wiring.LastCommand.IsCompleted);
        loaded.Set();
        Pump(() => rig.Wiring.LastCommand.IsCompleted);
        rig.Say("два");
        Pump(() => rig.Shown.Length == 1 && rig.Shown[0].Contains("EN:"));
        return true;
    });

    [Fact]
    public void Quit_ClosesTheSessionAndItsLog() => StaThread.Run(() =>
    {
        var engine = new StandInEngine { Holds = true };
        var rig = new Rig(this, engine);
        rig.SelectLocal();
        rig.Toggle();
        rig.Say("два");
        Pump(() => engine.Requests.Count == 1);

        rig.Window.HandleShortcut(Key.Q, ModifierKeys.Control);
        rig.Dispose();

        var log = Assert.Single(
            Directory.GetFiles(rig.LogFolder),
            path => !Path.GetFileName(path).Contains("Diagnostics", StringComparison.Ordinal));
        Assert.Equal("[10:00:01] Other > RU ✕ два", File.ReadAllLines(log)[^1]);
        return true;
    });

    [Fact]
    public void CopyAndJumpCommands_ActOnTheView() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        rig.SelectLocal();
        for (var index = 0; index < 100; index++)
        {
            rig.Say("раз");
        }

        Pump(() => rig.Shown.Length == 100);
        rig.List.SelectedIndex = 0;
        rig.Window.HandleShortcut(Key.C, ModifierKeys.Control);
        Find<ScrollViewer>(rig.List)!.ScrollToTop();
        Pump(() => !rig.Window.Lines.IsFollowing);

        rig.Window.HandleShortcut(Key.End, ModifierKeys.Control);

        Assert.True(rig.Window.Lines.IsFollowing);
        Assert.Equal([rig.Shown[0]], rig.Copied);
        return true;
    });

    [Fact]
    public void RetryDownloadsCommand_ClearsTheLowDiskState() => StaThread.Run(() =>
    {
        using var rig = new Rig(this, lowDisk: true);
        Assert.True(rig.Models.Downloads.LowDisk);

        rig.Window.Commands.Invoke(ShellCommand.RetryDownloads);
        Pump(() => rig.Wiring.LastCommand.IsCompleted);

        Assert.False(rig.Models.Downloads.LowDisk);
        return true;
    });

    [Fact]
    public void FirstRunWithoutModelFiles_NamesThemAndKeepsTranslationOff() => StaThread.Run(() =>
    {
        using var rig = new Rig(this, lowDisk: true, modelFiles: false);
        Assert.Equal(
            [Strings.BannerMissingReferenceDataAndDetector, Strings.BannerLowDisk],
            BannerStripTests.Texts(rig.Window.Banners));

        rig.SelectLocal();
        rig.Toggle();
        rig.Say("два");
        Pump(() => rig.Shown.Length == 1);

        Assert.Equal("[10:00:01] Other > два", rig.Shown[0]);
        Assert.Contains(Strings.BannerMissingReferenceDataAndDetector, BannerStripTests.Texts(rig.Window.Banners));
        return true;
    });

    [Fact]
    public void DetectorDownload_ShowsProgressThenAllowsTranslation() => StaThread.Run(() =>
    {
        using var publisher = new HeldDownload();
        using var rig = new Rig(this, publisher: publisher);
        var downloading = string.Format(Strings.BannerDownloadPercent, Strings.DownloadItemDetector, 50);

        Pump(() => BannerStripTests.Texts(rig.Window.Banners).Contains(downloading));
        Assert.Equal([Strings.BannerMissingDetector, downloading], BannerStripTests.Texts(rig.Window.Banners));
        publisher.Finish();
        Pump(() => BannerStripTests.Texts(rig.Window.Banners).Length == 0);

        rig.SelectLocal();
        rig.Toggle();
        rig.Say("два");
        Pump(() => rig.Shown.Length == 1 && rig.Shown[0].Contains("EN:"));
        return true;
    });

    [Fact]
    public void LowDisk_GoesOnRetryFromTheBanner() => StaThread.Run(() =>
    {
        using var rig = new Rig(this, lowDisk: true);
        Assert.Equal([Strings.BannerLowDisk], BannerStripTests.Texts(rig.Window.Banners));

        BannerStripTests.Click(rig.Window.Banners, 0, Strings.BannerRetry);
        Pump(() => BannerStripTests.Texts(rig.Window.Banners).Length == 0);
        return true;
    });

    [Fact]
    public void UnreadableLine_WarnsUntilTheSessionEnds() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        rig.SelectLocal();

        rig.Append("not a chat line\r\n");
        Pump(() => BannerStripTests.Texts(rig.Window.Banners).Contains(Strings.BannerUnreadableLines));
        rig.Logs.Release(rig.LocalLog);
        Pump(() => BannerStripTests.Texts(rig.Window.Banners).Length == 0);
        return true;
    });

    [Fact]
    public void SessionThatCannotStart_IsNamedUntilTheNextSelection() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        var notStarted = string.Format(Strings.BannerSessionNotStarted, "Local");
        FileStream? held = null;

        rig.SelectLocal(
            () => held = new FileStream(rig.LocalLog, FileMode.Open, FileAccess.Read, FileShare.None),
            () => rig.Wiring.LastCommand.IsCompleted
                && BannerStripTests.Texts(rig.Window.Banners).SequenceEqual([notStarted]));
        held!.Dispose();
        rig.SelectLocal();
        Pump(() => BannerStripTests.Texts(rig.Window.Banners).Length == 0);
        return true;
    });

    [Fact]
    public async Task ProductionParts_GiveTheLiteEngineItsName()
    {
        var started = startup.Start()!;

        var parts = SessionParts.Create(started.Settings, started.State!, started.Diagnostics);
        await using var models = parts.Models;

        Assert.Equal(["Lite"], parts.Engines.Keys);
        Assert.False(parts.CreateDetector().IsReady);
    }

    private static TextBlock PilotLine(System.Windows.Window window) =>
        (TextBlock)window.FindName("PilotAndChannelText");

    private static void Pump(Func<bool> done)
    {
        var waited = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(waited.Elapsed < Patience, "The expected state was not reached.");
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(10);
        }
    }

    private static T? Find<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if ((child as T ?? Find<T>(child)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class Rig : IDisposable
    {
        private readonly SessionWiringTests test;
        private bool disposed;

        public Rig(
            SessionWiringTests test,
            StandInEngine? engine = null,
            Func<ILanguageDetector>? detector = null,
            bool lowDisk = false,
            bool modelFiles = true,
            HttpMessageHandler? publisher = null)
        {
            this.test = test;
            var started = test.startup.Start()!;
            var state = started.State!;
            if (lowDisk)
            {
                using var connection = state.Connect();
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO app_flag (name, value, set_at) VALUES ('low-disk', '1', '2026-12-28')";
                command.ExecuteNonQuery();
            }

            var folder = new ModelFolder(Path.Combine(test.root, "models"), LiteEngine.RequiredFiles);
            Directory.CreateDirectory(folder.Root);
            if (modelFiles)
            {
                if (publisher is null)
                {
                    File.WriteAllBytes(folder.DetectorPath, [1]);
                }

                new SdeImporter(new TinySde(), new SdeImportOptions { MinimumShipTypes = 1, MinimumSolarSystems = 1 })
                    .Import(folder.ReferenceDatabasePath, CancellationToken.None);
            }

            Models = new ModelServices(
                folder,
                state,
                started.Diagnostics,
                publisher is null
                    ? new DownloadManager(state, started.Diagnostics)
                    : HeldDownload.ManagerFor(publisher, state, started.Diagnostics),
                new NoCatalogue(),
                _ => true);

            var eveFolder = Directory.CreateDirectory(started.Settings.General.EveLogFolder).FullName;
            LocalLog = Path.Combine(eveFolder, "Local_20261124_090000_1.txt");
            WriteHeader(LocalLog, "local", "Local");
            Logs.Hold(LocalLog);
            LogFolder = started.Settings.General.SayWhatLogFolder;

            var resources = new ResourceDictionary();
            Appearance = new ShellAppearance(started.Settings, _ => { }, resources, () => false, started.Diagnostics);
            Window = new MainWindow(Appearance, Copied.Add) { ShowActivated = false };
            Window.Resources.MergedDictionaries.Add(resources);
            Wiring = SessionWiring.Attach(
                Window,
                started.Settings,
                started.Diagnostics,
                new SessionParts(
                    Models,
                    new Dictionary<string, SayWhat.Core.Engines.IEngine> { ["Lite"] = engine ?? new StandInEngine() },
                    detector ?? (() => new StandInDetector()),
                    Logs,
                    new LogWatcherOptions(PollInterval: TimeSpan.FromMilliseconds(20), UseFileNotifications: false)));
            Window.Show();
        }

        public ShellAppearance Appearance { get; }

        public MainWindow Window { get; }

        public SessionWiring Wiring { get; }

        public ModelServices Models { get; }

        public HeldLogs Logs { get; } = new();

        public List<string> Copied { get; } = [];

        public string LocalLog { get; }

        public string LogFolder { get; }

        public ListBox List => (ListBox)Window.Lines.FindName("Lines");

        public string[] Shown => [.. List.Items.Cast<ChannelLineItem>().Select(item => item.DisplayText)];

        public void SelectLocal(Action? beforeChoosing = null, Func<bool>? reached = null) =>
            Select("Local", reached ?? (() => Window.Title == Title), beforeChoosing);

        public void Select(string channelName, Func<bool> reached, Action? beforeChoosing = null)
        {
            var waited = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                if (Window.OwnedWindows.OfType<PilotPickerWindow>().SingleOrDefault() is not { } picker)
                {
                    return;
                }

                var channels = (ListBox)picker.FindName("Channels");
                if (channels.Items.Count > 0)
                {
                    timer.Stop();
                    beforeChoosing?.Invoke();
                    channels.SelectedItem = channels.Items.Cast<LiveChannel>().Single(channel => channel.ChannelName == channelName);
                    ((Button)picker.FindName("SelectButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (waited.Elapsed > Patience)
                {
                    timer.Stop();
                    picker.Close();
                }
            };
            timer.Start();
            Window.HandleShortcut(Key.P, ModifierKeys.Control);
            Pump(reached);
        }

        public void Toggle()
        {
            Window.HandleShortcut(Key.T, ModifierKeys.Control);
            Pump(() => Wiring.LastCommand.IsCompleted);
        }

        public void Say(string text, string speaker = "Other", string? log = null) =>
            Append(ChatLine(speaker, text), log);

        public string ChatLine(string speaker, string text)
        {
            var index = ++test.second;
            return $"[ 2026.11.24 10:{index / 60:00}:{index % 60:00} ] {speaker} > {text}\r\n";
        }

        public void Append(string lines, string? log = null)
        {
            using var stream = new FileStream(log ?? LocalLog, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(Encoding.Unicode.GetBytes(lines));
        }

        public string OpenPrivateConversation(string channelName)
        {
            var path = Path.Combine(Path.GetDirectoryName(LocalLog)!, channelName + "_20261124_090100_1.txt");
            WriteHeader(path, "private_1", channelName);
            Logs.Hold(path);
            return path;
        }

        private static void WriteHeader(string path, string channelId, string channelName)
        {
            var header = string.Join(
                "\r\n",
                Rule,
                "  Channel ID:      " + channelId,
                "  Channel Name:    " + channelName,
                "  Listener:        Pilot One",
                "  Session started: 2026.11.24 09:00:00",
                Rule) + "\r\n";
            File.WriteAllText(path, header, Encoding.Unicode);
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Window.Close();
            Task.Run(() => Wiring.DisposeAsync().AsTask()).GetAwaiter().GetResult();
        }
    }
}
