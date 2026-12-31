using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SayWhat.App.Channel;
using SayWhat.App.PilotPicker;
using SayWhat.App.Resources;
using SayWhat.App.Session;
using SayWhat.App.Startup;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.LogIngest;
using SayWhat.Platform.Windows.Windowing;

namespace SayWhat.App.Tests;

public sealed partial class SessionWiringTests
{
    private const string LiveVariable = "SAYWHAT_LIVE_DOWNLOADS";
    private const string ReportVariable = "SAYWHAT_LIVE_REPORT";

    private static readonly TimeSpan LivePatience = TimeSpan.FromMinutes(10);

    [Fact]
    public void SwitchingToAPrivateConversation_ClearsTheViewAndKeepsTranslationOn() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        var conversation = rig.OpenPrivateConversation("Pilot Two");
        rig.SelectLocal();
        rig.Toggle();
        rig.Say("раз");
        Pump(() => rig.Shown.Length == 1 && rig.Shown[0].Contains("EN:"));

        rig.Select("Pilot Two", () => rig.Window.Title == "Pilot One · Pilot Two - SayWhat" && rig.Shown.Length == 0);
        rig.Say("два", log: conversation);
        rig.Say("три");
        rig.Say("четыре", log: conversation);
        Pump(() => rig.Shown.Length == 2 && rig.Shown.All(line => line.Contains("EN:")));

        Assert.EndsWith("Other > RU EN:два", rig.Shown[0]);
        Assert.EndsWith("Other > RU EN:четыре", rig.Shown[1]);
        return true;
    });

    [Fact]
    public void PilotPicker_SelectsAChannelWithTheKeyboardAlone() => StaThread.Run(() =>
    {
        using var rig = new Rig(this);
        var focused = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (rig.Window.OwnedWindows.OfType<PilotPickerWindow>().SingleOrDefault() is not { } picker
                || (ListBox)picker.FindName("Channels") is not { Items.Count: > 0 } channels)
            {
                return;
            }

            timer.Stop();
            Assert.Same(channels, FocusManager.GetFocusedElement(picker));
            focused = channels.IsKeyboardFocusWithin;
            if (focused)
            {
                Press(Key.Down);
                Press(Key.Enter);
            }
            else
            {
                picker.Close();
            }
        };
        timer.Start();

        rig.Window.HandleShortcut(Key.P, ModifierKeys.Control);

        Assert.SkipUnless(focused, "the test window did not get keyboard focus");
        Pump(() => rig.Window.Title == Title);
        return true;
    });

    [Fact]
    public void EveryLineState_ReachesTheViewAndTheSessionLogAlike() => StaThread.Run(() =>
    {
        var engine = new StandInEngine { HeldText = "warten", FailedText = "kaputt" };
        using var rig = new Rig(this, engine, () => new ByTextDetector());
        rig.SelectLocal();
        rig.Say("before");
        Pump(() => rig.Shown.Length == 1);
        rig.Toggle();
        rig.Say("mine", speaker: "Pilot One");
        rig.Say("notice", speaker: "EVE System");
        rig.Say("unsicher");
        rig.Say("english");
        rig.Say("fertig");
        rig.Say("kaputt");
        rig.Say("warten");
        Pump(() => rig.Shown.Length == 8 && rig.Shown[6].Contains('✕') && rig.Shown[7].Contains('…'));

        string[] shown = [.. rig.Shown];
        Assert.Equal(
            [
                "[10:00:01] Other > before",
                "[10:00:02] Pilot One > mine",
                "[10:00:03] EVE System > notice",
                "[10:00:04] Other > ? unsicher",
                "[10:00:05] Other > english",
                "[10:00:06] Other > RU EN:fertig",
                "[10:00:07] Other > RU ✕ kaputt",
                "[10:00:08] Other > RU … warten",
            ],
            shown);

        rig.Dispose();

        var log = Assert.Single(
            Directory.GetFiles(rig.LogFolder),
            path => !Path.GetFileName(path).Contains("Diagnostics", StringComparison.Ordinal));
        Assert.Equal([.. shown[..7], "[10:00:08] Other > RU ✕ warten"], File.ReadAllLines(log)[^8..]);
        return true;
    });

    [Fact]
    public void LongSession_KeepsTheWindowResponsiveAndRendersOnlyVisibleLines() => StaThread.Run(() =>
    {
        const int Lines = 5000;
        using var rig = new Rig(this);
        rig.SelectLocal();
        var burst = new StringBuilder();
        for (var index = 0; index < Lines; index++)
        {
            burst.Append(rig.ChatLine("Other", "line " + index));
        }

        var beats = 0;
        var sinceBeat = Stopwatch.StartNew();
        var longest = TimeSpan.Zero;
        var heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
        heartbeat.Tick += (_, _) =>
        {
            longest = sinceBeat.Elapsed > longest ? sinceBeat.Elapsed : longest;
            sinceBeat.Restart();
            beats++;
        };
        heartbeat.Start();
        rig.Append(burst.ToString());
        Pump(() => rig.List.Items.Count == Lines);
        var filled = beats;
        Pump(() => beats > filled);
        heartbeat.Stop();

        var rendered = Enumerable.Range(0, Lines)
            .Count(index => rig.List.ItemContainerGenerator.ContainerFromIndex(index) is not null);
        Assert.InRange(rendered, 1, 200);
        Assert.True(rig.Window.Lines.IsFollowing);
        Assert.True(longest < TimeSpan.FromSeconds(3), $"The window stopped responding for {longest}.");
        return true;
    });

    [Fact]
    public void Live_FreshFolderFirstRunReachesTranslatedLines() => StaThread.Run(() =>
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(LiveVariable) == "1", "live download checks are opt-in");
        var elapsed = Stopwatch.StartNew();
        var report = new List<string>();
        var seen = new HashSet<string>();
        var started = startup.Start()!;
        var eveFolder = Directory.CreateDirectory(started.Settings.General.EveLogFolder).FullName;
        using var log = OpenEveLog(Path.Combine(eveFolder, "Local_20261124_090000_1.txt"));
        var resources = new ResourceDictionary();
        var window = MainWindowComposition.Create(started, resources, () => false, new WindowsMonitorList());
        window.ShowActivated = false;
        window.Resources.MergedDictionaries.Add(resources);
        var parts = SessionParts.Create(started.Settings, started.State!, started.Diagnostics);
        var wiring = SessionWiring.Attach(window, started.Settings, started.Diagnostics, parts);
        try
        {
            window.Show();
            var list = (ListBox)window.Lines.FindName("Lines");
            string[] Shown() => [.. list.Items.Cast<ChannelLineItem>().Select(item => item.DisplayText)];
            void Wait(Func<bool> done) => PumpLive(
                () =>
                {
                    foreach (var text in BannerStripTests.Texts(window.Banners))
                    {
                        if (seen.Add(text))
                        {
                            report.Add($"{elapsed.Elapsed:mm\\:ss} banner: {text}");
                        }
                    }

                    return done();
                },
                () => string.Join(" | ", BannerStripTests.Texts(window.Banners).Concat(Shown())));

            Wait(() => BannerStripTests.Texts(window.Banners).Length == 0 && parts.Models.ReferenceData.Readiness.IsReady);
            report.Add($"{elapsed.Elapsed:mm\\:ss} names and detector ready, banner strip empty");
            Assert.Contains(Strings.BannerMissingReferenceDataAndDetector, seen);

            ChooseOnlyChannel(window, () => window.Title == Title, Wait);
            window.HandleShortcut(Key.T, ModifierKeys.Control);
            Wait(() => wiring.LastCommand.IsCompleted);

            string[] messages =
            [
                "Привет всем, кто-нибудь видел флот противника возле наших ворот?",
                "Сегодня вечером мы собираемся на добычу руды, присоединяйтесь к нам.",
                "Спасибо за помощь, без вас мы бы не справились с этим заданием.",
            ];
            for (var index = 0; index < messages.Length; index++)
            {
                var count = index + 1;
                Write(log, $"\uFEFF[ 2026.11.24 10:00:{count:00} ] Other > {messages[index]}\r\n");
                Wait(() => Shown().Length == count && !Shown()[^1].Contains('…'));
                report.Add($"{elapsed.Elapsed:mm\\:ss} line: {Shown()[^1]}");
                Wait(() => BannerStripTests.Texts(window.Banners).Length == 0);
            }

            var last = Shown()[^1];
            report.AddRange(Shown().Select(line => "final: " + line));
            Assert.StartsWith("[10:00:03] Other > RU ", last);
            Assert.DoesNotContain('✕', last);
            Assert.DoesNotContain(last, character => character is >= '\u0400' and <= '\u04FF');
        }
        finally
        {
            window.Close();
            Task.Run(() => wiring.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            WriteReport(report);
        }

        return true;
    });

    private static void Press(Key key)
    {
        var target = (UIElement)Keyboard.FocusedElement;
        var press = new System.Windows.Input.KeyEventArgs(
            Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        target.RaiseEvent(press);
        if (!press.Handled)
        {
            press.RoutedEvent = Keyboard.KeyDownEvent;
            target.RaiseEvent(press);
        }
    }

    private static FileStream OpenEveLog(string path)
    {
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        stream.Write(Encoding.Unicode.GetPreamble());
        Write(
            stream,
            string.Join(
                "\r\n",
                Rule,
                "  Channel ID:      local",
                "  Channel Name:    Local",
                "  Listener:        Pilot One",
                "  Session started: 2026.11.24 09:00:00",
                Rule) + "\r\n");
        return stream;
    }

    private static void Write(FileStream stream, string text)
    {
        stream.Write(Encoding.Unicode.GetBytes(text));
        stream.Flush();
    }

    private static void ChooseOnlyChannel(MainWindow window, Func<bool> reached, Action<Func<bool>> wait)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) =>
        {
            if (window.OwnedWindows.OfType<PilotPickerWindow>().SingleOrDefault() is { } picker
                && (ListBox)picker.FindName("Channels") is { Items.Count: > 0 } channels)
            {
                timer.Stop();
                channels.SelectedItem = channels.Items.Cast<LiveChannel>().Single();
                ((Button)picker.FindName("SelectButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            }
        };
        timer.Start();
        window.HandleShortcut(Key.P, ModifierKeys.Control);
        wait(reached);
    }

    private static void PumpLive(Func<bool> done, Func<string> state)
    {
        var waited = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(waited.Elapsed < LivePatience, "The expected state was not reached: " + state());
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(20);
        }
    }

    private static void WriteReport(List<string> report)
    {
        if (Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } path)
        {
            File.WriteAllLines(path, report);
        }
    }

    private sealed class ByTextDetector : ILanguageDetector
    {
        public bool IsReady => true;

        public DetectionResult Detect(string text) => text switch
        {
            "unsicher" => DetectionResult.Unknown(TextScript.Latin),
            "english" => new("en", 0.99, TextScript.Latin),
            _ => new("ru", 0.99, TextScript.Latin),
        };
    }
}
