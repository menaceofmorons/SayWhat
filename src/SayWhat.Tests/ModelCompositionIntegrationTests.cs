using System.Net;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Engines.Lite;
using static SayWhat.Tests.LiteTestSupport;

namespace SayWhat.Tests;

[Collection(SerialMemoryCollection.Name)]
public sealed class ModelCompositionIntegrationTests : IAsyncDisposable
{
    private const int FileSize = 64;
    private const int LargeFileSize = 200 * 1024;

    private static readonly string[] Published = ["de-en", "en-ru", "ru-en"];

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-composition-").FullName;
    private readonly List<ModelServices> composed = [];
    private readonly MovableClock clock = new();
    private readonly DiagnosticsLog diagnostics;
    private int disposedModels;

    public ModelCompositionIntegrationTests() =>
        diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static long PairSize => (long)FileSize * LiteEngine.RequiredFiles.Count;

    private static ThresholdSettings Thresholds => SettingsDefaults.Thresholds;

    private static EngineSettings Lite =>
        new(SettingsDefaults.LiteEngineName, EngineType.Lite, SettingsDefaults.LocalRequestTimeoutSeconds);

    private string ModelRoot => Path.Combine(root, "models");

    public async ValueTask DisposeAsync()
    {
        foreach (var services in composed)
        {
            await services.DisposeAsync();
        }

        diagnostics.Flush();
        await TemporaryDirectory.DeleteAsync(root);
    }

    [Fact]
    public async Task A_missing_pivot_downloads_on_first_need_and_translates_with_both_models_loaded()
    {
        var services = Compose();
        var engine = Engine(services);

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "ru", Token));

        Assert.Equal(2 * PairSize, pending.SizeBytes);
        Assert.IsType<PrepareResult.Ready>(await pending.Completion!);
        Assert.Equal("hallo|de-en|en-ru", (await engine.Translate("hallo", "de", "ru", Token)).Text);
        Assert.Equal(["lite/de-en", "lite/en-ru"], services.Host!.LoadedKeys.Order().ToArray());
        Assert.Equal(
            [ModelItem.LitePairId(new("de", "en")), ModelItem.LitePairId(new("en", "ru"))],
            services.Inventory.Items().Select(item => item.Id));
    }

    [Fact]
    public async Task An_unpublished_pair_is_recorded_in_the_shared_state_database()
    {
        var services = Compose();
        var engine = Engine(services);

        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "ko", Token));

        Assert.True(services.NoModelPairs.IsSkipped(new LanguagePair("de", "ko")));
        Assert.True(services.NoModelPairs.IsSkipped(new LanguagePair("en", "ko")));
    }

    [Theory]
    [InlineData(1, "lite/ru-en")]
    [InlineData(800, "lite/de-en,lite/ru-en")]
    public async Task The_memory_ceiling_setting_limits_what_stays_loaded(int ceilingMegabytes, string expected)
    {
        InstallLarge("de-en");
        InstallLarge("ru-en");
        var services = Compose();
        var engine = Engine(services, Thresholds with { MemoryCeilingMegabytes = ceilingMegabytes });

        await engine.Translate("hallo", "de", "en", Token);
        await engine.Translate("привет", "ru", "en", Token);

        Assert.Equal(expected.Split(','), services.Host!.LoadedKeys.Order().ToArray());
    }

    [Fact]
    public async Task The_idle_timeout_setting_unloads_an_unused_model()
    {
        Install(ModelRoot, "de-en");
        var services = Compose();
        var engine = Engine(services, Thresholds with { ModelIdleTimeoutMinutes = 3 });
        await engine.Translate("hallo", "de", "en", Token);

        clock.Advance(TimeSpan.FromMinutes(2));
        services.Host!.UnloadIdle();
        Assert.Equal(["lite/de-en"], services.Host.LoadedKeys);

        clock.Advance(TimeSpan.FromMinutes(1));
        services.Host.UnloadIdle();
        Assert.Empty(services.Host.LoadedKeys);
        Assert.Equal(1, disposedModels);
    }

    [Fact]
    public async Task The_request_timeout_setting_times_the_request_out_and_stops_inference()
    {
        Install(ModelRoot, "de-en");
        using var stopped = new ManualResetEventSlim();
        var services = Compose();
        var engine = services.CreateLiteEngine(
            Thresholds,
            Lite with { RequestTimeoutSeconds = 1 },
            _ => new BlockingTranslator(stopped));

        var attempts = 0;
        do
        {
            var result = await engine.Translate("hallo", "de", "en", Token);
            Assert.Equal(EngineErrorCategory.Timeout, result.Error!.Category);
        }
        while (!stopped.Wait(TimeSpan.FromSeconds(10), Token) && ++attempts < 6);

        Assert.True(stopped.IsSet);
    }

    [Fact]
    public async Task A_model_that_fails_to_load_is_recorded_in_diagnostics()
    {
        Install(ModelRoot, "de-en");
        var services = Compose();
        var engine = services.CreateLiteEngine(Thresholds, Lite, _ => throw new InvalidDataException("broken"));

        var result = await engine.Translate("hallo", "de", "en", Token);
        diagnostics.Flush();

        Assert.Equal(EngineErrorCategory.Unavailable, result.Error!.Category);
        Assert.Contains("lite/de-en: load", File.ReadAllText(diagnostics.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disposing_the_services_unloads_every_loaded_model()
    {
        Install(ModelRoot, "de-en");
        Install(ModelRoot, "en-ru");
        var services = Compose();
        var engine = Engine(services);
        await engine.Translate("hallo", "de", "ru", Token);

        await services.DisposeAsync();

        Assert.Equal(2, disposedModels);
        Assert.Empty(services.Host!.LoadedKeys);
    }

    private ModelServices Compose()
    {
        Directory.CreateDirectory(ModelRoot);
        var state = StateDatabase.Open(Path.Combine(root, "state.db"));
        var publisher = new RoutingHandler(Route);
        var services = new ModelServices(
            new ModelFolder(ModelRoot, LiteEngine.RequiredFiles),
            state,
            diagnostics,
            new DownloadManager(state, diagnostics, TimeProvider.System, publisher, _ => long.MaxValue),
            new XenovaModelCatalogue(new HttpClient(publisher)),
            _ => true,
            clock);
        composed.Add(services);
        return services;
    }

    private LiteEngine Engine(ModelServices services, ThresholdSettings? thresholds = null) =>
        services.CreateLiteEngine(
            thresholds ?? Thresholds,
            Lite,
            path => new TaggingTranslator(Path.GetFileName(path), () => Interlocked.Increment(ref disposedModels)));

    private void InstallLarge(string pair)
    {
        Install(ModelRoot, pair);
        foreach (var file in LiteEngine.RequiredFiles)
        {
            File.WriteAllBytes(Path.Combine(ModelRoot, "lite", pair, file), new byte[LargeFileSize]);
        }
    }

    private static (HttpStatusCode Status, string Body) Route(string url)
    {
        if (!Published.Any(pair => url.Contains($"opus-mt-{pair}", StringComparison.Ordinal)))
        {
            return (HttpStatusCode.NotFound, "");
        }

        return url.Contains("/api/models/", StringComparison.Ordinal)
            ? (HttpStatusCode.OK, ListingJson(FileSize))
            : (HttpStatusCode.OK, new string('x', FileSize));
    }

    private sealed class TaggingTranslator(string pair, Action disposed) : ILitePairTranslator
    {
        public string Translate(string text) => $"{text}|{pair}";

        public void Dispose() => disposed();
    }

    private sealed class BlockingTranslator(ManualResetEventSlim stopped) : ILitePairTranslator
    {
        public string Translate(string text) => throw new InvalidOperationException("called without a token");

        public string Translate(string text, CancellationToken cancellation)
        {
            if (text == LiteEngine.WarmUpLine)
            {
                return text;
            }

            if (cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(60)))
            {
                stopped.Set();
            }

            cancellation.ThrowIfCancellationRequested();
            return text;
        }

        public void Dispose()
        {
        }
    }

    private sealed class MovableClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
