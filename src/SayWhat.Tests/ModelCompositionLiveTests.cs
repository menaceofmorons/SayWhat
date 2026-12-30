using System.Diagnostics;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Engines.Lite;
using SayWhat.Platform.Windows;

namespace SayWhat.Tests;

[Collection(SerialMemoryCollection.Name)]
public sealed class ModelCompositionLiveTests : IDisposable
{
    private const string LiveVariable = "SAYWHAT_LIVE_DOWNLOADS";
    private const string ReportVariable = "SAYWHAT_LIVE_REPORT";
    private const string Sentence = "Das Wetter ist heute sehr schön, wir gehen morgen ins Kino.";
    private const long Mb = 1024 * 1024;
    private const int WarmUpCycles = 30;
    private const int Window = 15;
    private const long AllowedGrowthBytes = 60 * Mb;
    private const double LeastCountedShare = 0.85;
    private const double MostCountedShare = 1.25;

    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-live-composition-").FullName;
    private readonly List<string> report = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        WriteReport();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Live_an_empty_folder_fills_on_first_need_for_direct_and_pivot_then_repeats_without_growing()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(LiveVariable) == "1", "live download checks are opt-in");
        var diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30));
        var state = StateDatabase.Open(Path.Combine(root, "state.db"));
        var settings = SettingsDefaults.FirstRun("en", root, root, Path.Combine(root, "models"));
        var lite = settings.Engines.Single(engine => engine.Type == EngineType.Lite);

        await FirstLaunch(settings, lite, state, diagnostics);
        await SecondLaunch(settings, lite, state, diagnostics);
    }

    private async Task FirstLaunch(AppSettings settings, EngineSettings lite, StateDatabase state, DiagnosticsLog diagnostics)
    {
        await using var services = ModelServices.Create(settings.General, state, diagnostics, DetectorLoads);
        await Start(services);
        var engine = services.CreateLiteEngine(settings.Thresholds, lite);
        Assert.False(Directory.Exists(Path.Combine(settings.General.ModelFolder, "lite", "de-en")));

        await Download(engine, "de", "en");
        var direct = await engine.Translate(Sentence, "de", "en", Token);
        Assert.True(direct.IsSuccess, direct.Error?.Detail);
        Assert.Contains("weather", direct.Text, StringComparison.OrdinalIgnoreCase);
        report.Add($"direct de-en: {direct.Text}");
        report.Add($"after first load: counted {services.Host!.LoadedBytes / Mb} MB, files {services.Folder.SizeOf(new("de", "en")) / Mb} MB");

        await Download(engine, "de", "ru");
        var pivot = await engine.Translate(Sentence, "de", "ru", Token);
        Assert.True(pivot.IsSuccess, pivot.Error?.Detail);
        Assert.Contains("погод", pivot.Text, StringComparison.OrdinalIgnoreCase);
        report.Add($"pivot de-ru: {pivot.Text}");
        Assert.Equal(["lite/de-en", "lite/en-ru"], services.Host.LoadedKeys.Order().ToArray());
        report.Add($"pivot loaded after download: counted {services.Host.LoadedBytes / Mb} MB");

        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "ko", Token));
        Assert.True(services.NoModelPairs.IsSkipped(new LanguagePair("en", "ko")));

        await engine.Release();
        Assert.Empty(services.Host.LoadedKeys);
    }

    private async Task SecondLaunch(AppSettings settings, EngineSettings lite, StateDatabase state, DiagnosticsLog diagnostics)
    {
        await using var services = ModelServices.Create(settings.General, state, diagnostics, DetectorLoads);
        await Start(services);
        var engine = services.CreateLiteEngine(settings.Thresholds, lite);
        var before = Sample();

        var direct = await engine.Translate(Sentence, "de", "en", Token);
        Assert.True(direct.IsSuccess, direct.Error?.Detail);
        AssertCountedMatchesWorkingSet(services, "direct", [new("de", "en")], before);

        var pivot = await engine.Translate(Sentence, "de", "ru", Token);
        Assert.True(pivot.IsSuccess, pivot.Error?.Detail);
        Assert.Equal(["lite/de-en", "lite/en-ru"], services.Host!.LoadedKeys.Order().ToArray());
        AssertCountedMatchesWorkingSet(services, "pivot", [new("de", "en"), new("en", "ru")], before);

        var samples = new long[WarmUpCycles + (2 * Window)];
        for (var cycle = 0; cycle < samples.Length; cycle++)
        {
            await engine.Release();
            var result = await engine.Translate(Sentence, "de", "ru", Token);
            Assert.True(result.IsSuccess, result.Error?.Detail);
            await engine.Release();
            Assert.Empty(services.Host.LoadedKeys);
            samples[cycle] = Sample().Private;
        }

        var early = samples.Skip(WarmUpCycles).Take(Window).Max();
        var late = samples.TakeLast(Window).Max();
        var series = string.Join(", ", samples.Select(bytes => bytes / Mb));
        report.Add($"private MB after each load and unload of the pivot: {series}");
        Assert.True(late - early < AllowedGrowthBytes, $"private MB per cycle: {series}");
    }

    private void AssertCountedMatchesWorkingSet(
        ModelServices services,
        string route,
        LanguagePair[] pairs,
        (long WorkingSet, long Private) before)
    {
        var after = Sample();
        var counted = services.Host!.LoadedBytes;
        var files = pairs.Sum(services.Folder.SizeOf);
        var workingSet = after.WorkingSet - before.WorkingSet;
        var figures =
            $"{route} on a later launch: counted {counted / Mb} MB, working set growth {workingSet / Mb} MB, " +
            $"private growth {(after.Private - before.Private) / Mb} MB, files {files / Mb} MB";
        report.Add(figures);
        Assert.True(counted >= workingSet * LeastCountedShare, figures);
        Assert.True(counted <= workingSet * MostCountedShare, figures);
    }

    private static async Task Start(ModelServices services)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.ReferenceData.ReadinessChanged += readiness =>
        {
            if (readiness.IsReady)
            {
                ready.TrySetResult();
            }
        };
        services.Start();
        if (!services.ReferenceData.Readiness.IsReady)
        {
            await ready.Task.WaitAsync(Patience, Token);
        }
    }

    private async Task Download(LiteEngine engine, string source, string target)
    {
        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare(source, target, Token));
        report.Add($"{source}-{target}: pending, {pending.SizeBytes / Mb} MB to download");
        var outcome = await pending.Completion!.WaitAsync(Patience, Token);
        Assert.True(outcome is PrepareResult.Ready, outcome.ToString());
    }

    private static (long WorkingSet, long Private) Sample()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        using var process = Process.GetCurrentProcess();
        return (process.WorkingSet64, process.PrivateMemorySize64);
    }

    private static bool DetectorLoads(string path)
    {
        using var detector = new FastTextLanguageDetector(path);
        return detector.IsReady;
    }

    private void WriteReport()
    {
        if (report.Count > 0 && Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } path)
        {
            File.AppendAllLines(path, report);
        }
    }
}
