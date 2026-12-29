using System.Collections.Concurrent;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Engines.Lite;
using SayWhat.Platform.Windows;

namespace SayWhat.Tests;

public sealed class ModelServicesLiveTests : IDisposable
{
    private const string LiveVariable = "SAYWHAT_LIVE_DOWNLOADS";
    private const string ReportVariable = "SAYWHAT_LIVE_REPORT";
    private const long InterruptAfter = 20L * 1024 * 1024;

    private static readonly LanguagePair Pair = new("de", "en");
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(10);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-live-download-").FullName;
    private readonly ConcurrentQueue<Exchange> exchanges = new();
    private readonly List<string> report = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task Live_EmptyFolderGetsEveryItemFromThePublishersWithOneDownloadResumed()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(LiveVariable) == "1", "live download checks are opt-in");
        var diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30));
        var state = StateDatabase.Open(Path.Combine(root, "state.db"));
        var settings = SettingsDefaults.FirstRun("en", root, root, Path.Combine(root, "models")).General;
        try
        {
            var held = await FetchReferenceItemsAndInterruptThePair(settings, state, diagnostics);
            await ResumeThePair(settings, state, diagnostics, held);
            await AskTheCatalogueThroughTheShippedComposition(settings, state, diagnostics);

            report.Add("hosts contacted: " + string.Join(", ", exchanges.Select(e => e.Source.IdnHost).Distinct().Order()));
            Assert.All(exchanges, e => Assert.True(DownloadSources.IsAllowed(e.Source), e.Source.Host));
        }
        finally
        {
            WriteReport(diagnostics);
        }
    }

    private async Task<long> FetchReferenceItemsAndInterruptThePair(
        GeneralSettings settings,
        StateDatabase state,
        DiagnosticsLog diagnostics)
    {
        await using var services = Compose(settings, state, diagnostics);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.ReferenceData.ReadinessChanged += readiness =>
        {
            if (readiness.IsReady)
            {
                ready.TrySetResult();
            }
        };
        var interrupt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.Downloads.Progressed += progress =>
        {
            if (progress.ItemId == ModelItem.LitePairId(Pair)
                && progress.BytesReceived >= InterruptAfter
                && interrupt.TrySetResult())
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(500));
            }
        };

        services.Start();
        await ready.Task.WaitAsync(Patience, Token);

        var reference = new ReferenceDatabase(services.Folder.ReferenceDatabasePath);
        report.Add($"SDE version: {reference.SdeVersion}");
        report.Add($"reference database: {new FileInfo(services.Folder.ReferenceDatabasePath).Length} bytes");
        report.Add($"detector: {new FileInfo(services.Folder.DetectorPath).Length} bytes");

        var download = services.Pairs.DownloadAsync(Pair, LoadCheck(services.Folder), Token);
        await interrupt.Task.WaitAsync(Patience, Token);
        await services.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);

        var held = Directory.GetFiles(services.Folder.PathFor(Pair), "*" + DownloadManager.PartialSuffix, SearchOption.AllDirectories)
            .Sum(file => new FileInfo(file).Length);
        report.Add($"pair interrupted with {held} bytes held");
        Assert.False(services.Folder.IsComplete(Pair));
        return held;
    }

    private async Task ResumeThePair(
        GeneralSettings settings,
        StateDatabase state,
        DiagnosticsLog diagnostics,
        long held)
    {
        await using var services = Compose(settings, state, diagnostics);
        var before = exchanges.Count;
        services.Start();
        Assert.True(services.ReferenceData.Readiness.IsReady);

        var result = await services.Pairs.DownloadAsync(Pair, LoadCheck(services.Folder), Token).WaitAsync(Patience, Token);

        Assert.True(result!.Succeeded, result.Detail);
        var size = services.Folder.SizeOf(Pair);
        var resumed = exchanges.Skip(before).ToArray();
        var fetched = resumed.Where(e => e.Status is 200 or 206).Where(e => !e.Source.AbsolutePath.StartsWith("/api/models/", StringComparison.Ordinal)).Sum(e => e.Length);
        report.Add($"pair complete: {size} bytes; second launch fetched {fetched} bytes");
        foreach (var exchange in resumed)
        {
            report.Add($"  {exchange.Status} {exchange.Source.IdnHost} {Path.GetFileName(exchange.Source.AbsolutePath)} from {exchange.From?.ToString() ?? "start"}");
        }

        Assert.Contains(resumed, e => e.Status == 206 && e.From > 0);
        Assert.True(fetched <= size - (held / 2), $"fetched {fetched} of {size} with {held} held");

        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        IEngine engine = new LiteEngine(services.Folder, services.Catalogue, () => host, LitePairTranslator.Load, TimeSpan.FromSeconds(120));
        var translation = await engine.Translate("Das Wetter ist heute sehr schön.", "de", "en", Token);
        report.Add($"translation: {translation.Text ?? translation.Error?.Detail}");
        Assert.Contains("weather", translation.Text, StringComparison.OrdinalIgnoreCase);
        await engine.Release();
    }

    private async Task AskTheCatalogueThroughTheShippedComposition(
        GeneralSettings settings,
        StateDatabase state,
        DiagnosticsLog diagnostics)
    {
        await using var services = ModelServices.Create(settings, state, diagnostics, DetectorLoads);
        services.Start();

        var published = await services.Catalogue.FindSizeAsync(new LanguagePair("ru", "en"), Token);
        var unpublished = await services.Catalogue.FindSizeAsync(new LanguagePair("ko", "de"), Token);

        report.Add($"shipped composition catalogue: ru-en {published?.ToString() ?? "none"}, ko-de {unpublished?.ToString() ?? "none"}");
        Assert.True(services.ReferenceData.Readiness.IsReady);
        Assert.NotNull(published);
        Assert.Null(unpublished);
    }

    private ModelServices Compose(GeneralSettings settings, StateDatabase state, DiagnosticsLog diagnostics)
    {
        var folder = ModelFolder.FromSettings(settings, LiteEngine.RequiredFiles);
        var recorder = new Recorder(exchanges);
        return new ModelServices(
            folder,
            state,
            diagnostics,
            new DownloadManager(
                state,
                diagnostics,
                TimeProvider.System,
                recorder,
                path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace),
            new XenovaModelCatalogue(new HttpClient(new Recorder(exchanges))),
            DetectorLoads);
    }

    private static bool DetectorLoads(string path)
    {
        using var detector = new FastTextLanguageDetector(path);
        return detector.IsReady;
    }

    private static Func<CancellationToken, Task<bool>> LoadCheck(ModelFolder folder) => _ =>
    {
        using var translator = LitePairTranslator.Load(folder.PathFor(Pair));
        return Task.FromResult(true);
    };

    private void WriteReport(DiagnosticsLog diagnostics)
    {
        if (Environment.GetEnvironmentVariable(ReportVariable) is not { Length: > 0 } path)
        {
            return;
        }

        diagnostics.Flush();
        var recorded = File.Exists(diagnostics.FilePath) ? File.ReadAllLines(diagnostics.FilePath) : [];
        File.WriteAllLines(path, [.. report, "diagnostics:", .. recorded]);
    }

    private sealed record Exchange(Uri Source, long? From, int Status, long Length);

    private sealed class Recorder(ConcurrentQueue<Exchange> exchanges)
        : DelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            exchanges.Enqueue(new Exchange(
                request.RequestUri!,
                request.Headers.Range?.Ranges.Single().From,
                (int)response.StatusCode,
                response.Content.Headers.ContentLength ?? 0));
            return response;
        }
    }
}
