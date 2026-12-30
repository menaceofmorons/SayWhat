using SayWhat.Core.Lines;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Platform.Windows;

namespace SayWhat.Tests;

public sealed partial class SessionIntegrationTests
{
    private const string LiveVariable = "SAYWHAT_LIVE_DOWNLOADS";
    private const string ReportVariable = "SAYWHAT_LIVE_REPORT";

    // TUNE: first use downloads two models, so lines must outlast the download.
    private const int LiveMaximumWaitSeconds = 600;

    private static readonly TimeSpan LivePatience = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task Live_a_session_translates_with_real_Lite_models_from_start_to_close()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(LiveVariable) == "1", "live download checks are opt-in");
        await ComposeLive();
        var file = WriteChannels("Local")["Local"];
        Assert.True(Manager.SetTranslation(true));
        Assert.True(Manager.SelectChannel(Manager.ListLivePilots().Single().Channels.Single()));
        var info = Manager.ActiveSession!;

        Say(file, "Other", "Das Wetter ist heute sehr schön, wir gehen morgen ins Kino.");
        Say(file, "Other", "Сегодня очень хорошая погода, завтра мы пойдём в кино.");
        Say(file, "Other", "Wir treffen uns morgen in Jita und fliegen dann zusammen weiter.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(LivePatience);
        while (View.Length < 3 || View.Any(line => line.State == LineState.Pending))
        {
            await Task.Delay(Settle, limit.Token);
        }

        var shown = View;
        await Manager.DisposeAsync();
        var log = LogBody(info);
        if (Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } report)
        {
            File.AppendAllLines(report, log);
        }

        Assert.All(shown, line => Assert.Equal(LineState.Translated, line.State));
        Assert.Equal(["de", "ru", "de"], shown.Select(line => line.LanguageCode));
        Assert.Contains("weather", shown[0].TranslatedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tomorrow", shown[1].TranslatedText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Jita", shown[2].TranslatedText, StringComparison.Ordinal);
        Assert.Equal(3, log.Length);
        Assert.DoesNotContain(log, line => line.Contains(LineLayout.PendingMarker, StringComparison.Ordinal));
    }

    private async Task ComposeLive()
    {
        var settings = SettingsDefaults.FirstRun("en", eveFolder, logFolder, Path.Combine(root, "models")) with
        {
            Thresholds = SettingsDefaults.Thresholds with { MaximumWaitSeconds = LiveMaximumWaitSeconds },
        };
        models = ModelServices.Create(
            settings.General, StateDatabase.Open(Path.Combine(root, "state.db")), diagnostics, DetectorLoads);
        models.Start();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(LivePatience);
        while (!models.ReferenceData.Readiness.IsReady)
        {
            await Task.Delay(Settle, limit.Token);
        }

        var lite = settings.Engines.Single(engine => engine.Type == EngineType.Lite);
        Manage(
            settings,
            models.CreateLiteEngine(settings.Thresholds, lite),
            () => new FastTextLanguageDetector(models.Folder.DetectorPath));
    }

    private static bool DetectorLoads(string path)
    {
        using var detector = new FastTextLanguageDetector(path);
        return detector.IsReady;
    }
}
