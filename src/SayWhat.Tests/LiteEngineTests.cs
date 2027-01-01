using System.Net;
using System.Text;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Engines.Lite;
using static SayWhat.Tests.LiteTestSupport;

namespace SayWhat.Tests;

public sealed partial class LiteEngineTests : IAsyncDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "saywhat-lite-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCatalogue catalogue = new();
    private readonly List<ModelHost> hosts = [];
    private readonly ModelFolder folder;

    public LiteEngineTests()
    {
        folder = new ModelFolder(root, LiteEngine.RequiredFiles);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in hosts)
        {
            host.Dispose();
        }

        await TemporaryDirectory.DeleteAsync(root);
    }

    [Fact]
    public void Describe_reports_lite_local_characters_without_usage()
    {
        var description = Engine().Describe();

        Assert.Equal("Lite", description.EngineType);
        Assert.Equal(EngineLocality.Local, description.Locality);
        Assert.Equal("characters", description.UsageUnit);
        Assert.False(description.ReportsUsage);
        Assert.Equal(LiteEngine.MaxParallelRequests, description.MaxParallelRequests);
    }

    [Fact]
    public void Lite_exposes_exactly_the_interface_operations()
    {
        Assert.Equal(
            ["Describe", "Prepare", "Release", "Translate"],
            typeof(LiteEngine).GetMethods().Where(m => m.DeclaringType == typeof(LiteEngine) && !m.IsStatic && !m.IsSpecialName)
                .Select(m => m.Name).Order().ToArray());
    }

    [Fact]
    public async Task Prepare_is_ready_when_the_pair_is_on_disk()
    {
        Install(root, "de-en");

        Assert.IsType<PrepareResult.Ready>(await Engine().Prepare("de", "en", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Prepare_needs_download_with_the_publisher_size()
    {
        catalogue.Sizes["de-en"] = 1234;

        var result = Assert.IsType<PrepareResult.NeedsDownload>(await Engine().Prepare("de", "en", TestContext.Current.CancellationToken));
        Assert.Equal(1234, result.SizeBytes);
    }

    [Fact]
    public async Task Prepare_is_no_model_when_the_pair_is_unpublished()
    {
        Assert.IsType<PrepareResult.NoModel>(await Engine().Prepare("ru", "ko", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Prepare_pivot_needs_both_halves()
    {
        Install(root, "de-en");
        Assert.IsType<PrepareResult.NoModel>(await Engine().Prepare("de", "ru", TestContext.Current.CancellationToken));

        catalogue.Sizes["en-ru"] = 500;
        var result = Assert.IsType<PrepareResult.NeedsDownload>(await Engine().Prepare("de", "ru", TestContext.Current.CancellationToken));
        Assert.Equal(500, result.SizeBytes);

        Install(root, "en-ru");
        Assert.IsType<PrepareResult.Ready>(await Engine().Prepare("de", "ru", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Prepare_english_source_without_a_direct_model_is_no_model()
    {
        Install(root, "en-de");

        Assert.IsType<PrepareResult.NoModel>(await Engine().Prepare("en", "ko", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Translate_uses_the_direct_pair()
    {
        Install(root, "de-en");

        var result = await Engine().Translate("hallo", "de", "en", TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("hallo|de-en", result.Text);
        Assert.Null(result.Usage);
    }

    [Fact]
    public async Task Translate_pivots_through_english_with_both_models_resident()
    {
        Install(root, "de-en");
        Install(root, "en-ru");
        ModelHost? host = null;
        var residentDuringChain = new List<string>();
        var engine = Engine(hostOut: h => host = h, onTranslate: pair =>
        {
            residentDuringChain.AddRange(host!.LoadedKeys);
        });

        var result = await engine.Translate("hallo", "de", "ru", TestContext.Current.CancellationToken);

        Assert.Equal("hallo|de-en|en-ru", result.Text);
        Assert.Contains("lite/de-en", residentDuringChain);
        Assert.Contains("lite/en-ru", residentDuringChain);
    }

    [Fact]
    public async Task Memory_the_first_inference_allocates_is_counted_with_the_load()
    {
        Install(root, "de-en");
        Install(root, "en-ru");
        foreach (var pair in new[] { "de-en", "en-ru" })
        {
            File.WriteAllBytes(Path.Combine(root, "lite", pair, LiteEngine.EncoderFile), new byte[100]);
        }

        var memory = 1000L;
        var allocated = new HashSet<string>();
        void Infer(string pair)
        {
            if (allocated.Add(pair))
            {
                memory += 140;
            }
        }

        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System, memoryInUse: () => memory);
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => host,
            path =>
            {
                memory += 200;
                return new FakeTranslator(Path.GetFileName(path), Infer, null, null) { OnWarmUp = Infer };
            },
            TimeSpan.FromSeconds(30));

        Assert.True((await engine.Translate("hallo", "de", "ru", TestContext.Current.CancellationToken)).IsSuccess);

        Assert.Equal(2 * (200 + 140), host.LoadedBytes);
    }

    [Fact]
    public async Task A_pair_not_yet_measured_makes_room_for_about_three_times_its_file_size()
    {
        foreach (var pair in new[] { "de-en", "fr-en", "es-en" })
        {
            Install(root, pair);
            File.WriteAllBytes(Path.Combine(root, "lite", pair, LiteEngine.EncoderFile), new byte[96]);
        }

        var memory = 1000L;
        var disposed = new List<string>();
        var disposedBeforeThirdLoad = new List<string>();
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 700, TimeProvider.System, memoryInUse: () => memory);
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => host,
            path =>
            {
                if (Path.GetFileName(path) == "es-en")
                {
                    disposedBeforeThirdLoad.AddRange(disposed);
                }

                memory += 300;
                return new FakeTranslator(Path.GetFileName(path), null, null, pair =>
                {
                    disposed.Add(pair);
                    memory -= 300;
                });
            },
            TimeSpan.FromSeconds(30));

        foreach (var source in new[] { "de", "fr", "es" })
        {
            Assert.True((await engine.Translate("hallo", source, "en", TestContext.Current.CancellationToken)).IsSuccess);
        }

        Assert.Equal(["de-en"], disposedBeforeThirdLoad);
        Assert.Equal(600, host.LoadedBytes);
    }

    [Fact]
    public async Task A_request_that_gives_up_returns_only_after_releasing_its_queued_load()
    {
        Install(root, "de-en");
        using var clock = new HeldClock();
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, clock);
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => host,
            path => new FakeTranslator(Path.GetFileName(path), null, null, null),
            TimeSpan.FromSeconds(60));
        using var cancel = new CancellationTokenSource();

        var translation = engine.Translate("hi", "de", "en", cancel.Token);
        Assert.True(clock.Reached.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        await cancel.CancelAsync();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        var returnedWhileClaiming = translation.IsCompleted;
        clock.Resume.Set();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => translation);
        Assert.False(returnedWhileClaiming);
    }

    private sealed class HeldClock : TimeProvider, IDisposable
    {
        public ManualResetEventSlim Reached { get; } = new();

        public ManualResetEventSlim Resume { get; } = new();

        public override DateTimeOffset GetUtcNow()
        {
            Reached.Set();
            Resume.Wait(TimeSpan.FromSeconds(60));
            return base.GetUtcNow();
        }

        public void Dispose()
        {
            Reached.Dispose();
            Resume.Dispose();
        }
    }

    [Fact]
    public async Task Each_model_load_runs_one_warm_up_line_before_any_real_line()
    {
        Install(root, "de-en");
        var lines = new List<string>();
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        var engine = new LiteEngine(folder, catalogue, () => host, _ => new RecordingTranslator(lines), TimeSpan.FromSeconds(30));

        await engine.Translate("a", "de", "en", TestContext.Current.CancellationToken);
        await engine.Translate("b", "de", "en", TestContext.Current.CancellationToken);
        await engine.Release();
        await engine.Translate("c", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal([LiteEngine.WarmUpLine, "a", "b", LiteEngine.WarmUpLine, "c"], lines);
    }

    [Fact]
    public async Task A_failed_warm_up_does_not_fail_the_load()
    {
        Install(root, "de-en");
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => host,
            path => new FakeTranslator(Path.GetFileName(path), null, null, null)
            {
                OnWarmUp = _ => throw new InvalidDataException("warm-up"),
            },
            TimeSpan.FromSeconds(30));

        var result = await engine.Translate("hallo", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal("hallo|de-en", result.Text);
    }

    [Fact]
    public async Task Translate_without_a_route_is_no_model()
    {
        var result = await Engine().Translate("hi", "ru", "ko", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.NoModel, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_with_a_model_not_yet_downloaded_is_unavailable()
    {
        catalogue.Sizes["de-en"] = 10;

        var result = await Engine().Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.Unavailable, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_with_an_unreachable_catalogue_is_unavailable()
    {
        catalogue.Fails = true;

        var result = await Engine().Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.Unavailable, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_with_a_model_that_fails_to_load_is_unavailable()
    {
        Install(root, "de-en");

        var result = await Engine(loadFails: true).Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.Unavailable, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_that_throws_in_inference_is_bad_response()
    {
        Install(root, "de-en");

        var result = await Engine(onTranslate: _ => throw new InvalidOperationException("boom")).Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.BadResponse, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_that_returns_empty_text_is_bad_response()
    {
        Install(root, "de-en");

        var result = await Engine(output: _ => "  ").Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.BadResponse, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_that_exceeds_the_request_timeout_is_timeout()
    {
        Install(root, "de-en");
        using var gate = new ManualResetEventSlim();
        var engine = Engine(timeout: TimeSpan.FromMilliseconds(100), onTranslate: _ => gate.Wait(TimeSpan.FromSeconds(30)));

        var result = await engine.Translate("hi", "de", "en", TestContext.Current.CancellationToken);
        gate.Set();

        Assert.Equal(EngineErrorCategory.Timeout, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_maps_an_http_client_timeout_during_route_resolution_to_timeout()
    {
        var client = new HttpClient(new ThrowingHandler(() => new TaskCanceledException("timed out")));
        var engine = Engine(new XenovaModelCatalogue(client));

        var result = await engine.Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.Timeout, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_bounds_route_resolution_by_the_request_timeout()
    {
        var client = new HttpClient(new HangingHandler());
        var engine = Engine(new XenovaModelCatalogue(client), TimeSpan.FromMilliseconds(100));

        var result = await engine.Translate("hi", "de", "en", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.Timeout, result.Error!.Category);
    }

    [Fact]
    public async Task Translate_honours_caller_cancellation_during_route_resolution()
    {
        using var cts = new CancellationTokenSource();
        var client = new HttpClient(new HangingHandler());
        var engine = Engine(new XenovaModelCatalogue(client));

        var pending = engine.Translate("hi", "de", "en", cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task Translate_honours_caller_cancellation()
    {
        Install(root, "de-en");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Engine().Translate("hi", "de", "en", cts.Token));
    }

    [Fact]
    public async Task Release_frees_loaded_models_and_the_engine_still_works_afterwards()
    {
        Install(root, "de-en");
        var disposed = new List<string>();
        var engine = Engine(onDispose: disposed.Add);
        await engine.Translate("a", "de", "en", TestContext.Current.CancellationToken);

        await engine.Release();
        await engine.Release();

        Assert.Single(disposed);
        Assert.True((await engine.Translate("b", "de", "en", TestContext.Current.CancellationToken)).IsSuccess);
    }

    [Fact]
    public async Task Release_during_a_translation_frees_the_model_only_after_it_finishes()
    {
        Install(root, "de-en");
        using var started = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        using var disposed = new ManualResetEventSlim();
        var engine = Engine(
            onTranslate: _ =>
            {
                started.Set();
                gate.Wait(TimeSpan.FromSeconds(30));
            },
            onDispose: _ => disposed.Set());
        var translation = engine.Translate("hi", "de", "en", TestContext.Current.CancellationToken);
        Assert.True(started.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        await engine.Release();
        var disposedWhileInUse = disposed.IsSet;
        gate.Set();

        Assert.True((await translation).IsSuccess);
        Assert.False(disposedWhileInUse);
        Assert.True(disposed.IsSet);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_during_a_model_load_frees_the_model_when_the_request_gives_up(bool timesOut)
    {
        Install(root, "de-en");
        using var loading = new ManualResetEventSlim();
        using var gate = new ManualResetEventSlim();
        using var disposed = new ManualResetEventSlim();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => host,
            path =>
            {
                loading.Set();
                gate.Wait(TimeSpan.FromSeconds(60));
                return new FakeTranslator(Path.GetFileName(path), null, null, _ => disposed.Set());
            },
            TimeSpan.FromSeconds(timesOut ? 5 : 60));
        var translation = engine.Translate("hi", "de", "en", cancel.Token);
        Assert.True(loading.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

        await engine.Release();
        if (timesOut)
        {
            Assert.Equal(EngineErrorCategory.Timeout, (await translation).Error!.Category);
        }
        else
        {
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => translation);
        }

        gate.Set();

        Assert.True(disposed.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Empty(host.LoadedKeys);
    }

    [Fact]
    public async Task Catalogue_reads_the_total_size_of_the_required_files()
    {
        var files = string.Join(",", LiteEngine.RequiredFiles.Select(f => $"{{\"rfilename\":\"{f}\",\"size\":10}}"));
        var catalogue = new XenovaModelCatalogue(new HttpClient(new StubHandler(HttpStatusCode.OK, $"{{\"siblings\":[{files}]}}")));

        Assert.Equal(10L * LiteEngine.RequiredFiles.Count, await catalogue.FindSizeAsync(new LanguagePair("de", "en"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Catalogue_returns_null_for_an_unpublished_pair_or_incomplete_listing()
    {
        var missing = new XenovaModelCatalogue(new HttpClient(new StubHandler(HttpStatusCode.NotFound, "")));
        var incomplete = new XenovaModelCatalogue(new HttpClient(new StubHandler(HttpStatusCode.OK, "{\"siblings\":[{\"rfilename\":\"vocab.json\",\"size\":1}]}")));

        Assert.Null(await missing.FindSizeAsync(new LanguagePair("ru", "ko"), TestContext.Current.CancellationToken));
        Assert.Null(await incomplete.FindSizeAsync(new LanguagePair("de", "en"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("de-en", "de", "en", "Das Wetter ist heute sehr schön.", new[] { "weather" })]
    [InlineData("de-en,en-ru", "de", "ru", "Das Wetter ist heute sehr schön.", new[] { "погод" })]
    public async Task Live_translation_for_direct_and_pivot_pairs(string pairs, string source, string target, string line, string[] expected)
    {
        using var live = await LiveModelFolder.CreateAsync("saywhat-lite-live-", pairs.Split(','));
        Assert.SkipUnless(live is not null, "model files not in the local test cache");
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        var engine = new LiteEngine(
            new ModelFolder(live.Root, LiteEngine.RequiredFiles),
            catalogue,
            () => host,
            LitePairTranslator.Load,
            TimeSpan.FromSeconds(120));

        Assert.IsType<PrepareResult.Ready>(await engine.Prepare(source, target, TestContext.Current.CancellationToken));
        var result = await engine.Translate(line, source, target, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.Error?.Detail);
        Assert.Contains(expected, word => result.Text!.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (pairs.Contains(','))
        {
            Assert.Equal(2, host.LoadedKeys.Count);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Catalogue_treats_a_missing_repository_as_unpublished(HttpStatusCode status)
    {
        var catalogue = new XenovaModelCatalogue(new HttpClient(new StubHandler(status, "")));

        Assert.Null(await catalogue.FindSizeAsync(new LanguagePair("de", "ru"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Catalogue_throws_on_server_errors(HttpStatusCode status)
    {
        var catalogue = new XenovaModelCatalogue(new HttpClient(new StubHandler(status, "")));

        await Assert.ThrowsAsync<HttpRequestException>(() => catalogue.FindSizeAsync(new LanguagePair("de", "en"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Missing_direct_repository_resolves_to_the_pivot_route_with_download_sizes(HttpStatusCode missing)
    {
        var listing = ListingJson(10);
        var client = new HttpClient(new RoutingHandler(url =>
            url.Contains("opus-mt-de-en") || url.Contains("opus-mt-en-ru") ? (HttpStatusCode.OK, listing) : (missing, "")));

        var prepared = await Engine(new XenovaModelCatalogue(client)).Prepare("de", "ru", TestContext.Current.CancellationToken);

        var download = Assert.IsType<PrepareResult.NeedsDownload>(prepared);
        Assert.Equal(20L * LiteEngine.RequiredFiles.Count, download.SizeBytes);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Missing_repositories_without_a_route_are_no_model(HttpStatusCode missing)
    {
        var client = new HttpClient(new StubHandler(missing, ""));

        var prepared = await Engine(new XenovaModelCatalogue(client)).Prepare("ru", "ko", TestContext.Current.CancellationToken);
        var translated = await Engine(new XenovaModelCatalogue(client)).Translate("hi", "ru", "ko", TestContext.Current.CancellationToken);

        Assert.IsType<PrepareResult.NoModel>(prepared);
        Assert.Equal(EngineErrorCategory.NoModel, translated.Error!.Category);
    }

    [Fact]
    public async Task Missing_direct_repository_pivots_through_english_on_translate()
    {
        Install(root, "de-en");
        Install(root, "en-ru");
        var client = new HttpClient(new StubHandler(HttpStatusCode.Unauthorized, ""));

        var result = await Engine(new XenovaModelCatalogue(client)).Translate("hallo", "de", "ru", TestContext.Current.CancellationToken);

        Assert.Equal("hallo|de-en|en-ru", result.Text);
    }

    [Fact]
    public async Task Server_error_from_the_catalogue_is_unavailable()
    {
        var client = new HttpClient(new StubHandler(HttpStatusCode.InternalServerError, ""));

        var result = await Engine(new XenovaModelCatalogue(client)).Translate("hi", "de", "ru", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.Unavailable, result.Error!.Category);
    }

    [Fact]
    public async Task Live_catalogue_resolves_the_pivot_route_for_german_to_russian()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SAYWHAT_FETCH_TEST_MODELS") == "1", "live catalogue checks are opt-in");
        using var client = new HttpClient();

        var prepared = await Engine(new XenovaModelCatalogue(client)).Prepare("de", "ru", TestContext.Current.CancellationToken);

        Assert.IsType<PrepareResult.NeedsDownload>(prepared);
    }

    [Theory]
    [InlineData("../evil", "en")]
    [InlineData("de", "en/../..")]
    [InlineData("d e", "en")]
    [InlineData("", "en")]
    [InlineData("de\\x", "en")]
    public async Task Invalid_language_codes_are_no_model_and_never_reach_the_catalogue(string source, string target)
    {
        var engine = Engine(new XenovaModelCatalogue(new HttpClient(new ThrowingHandler(() => new InvalidOperationException("reached catalogue")))));

        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare(source, target, TestContext.Current.CancellationToken));
        Assert.Equal(EngineErrorCategory.NoModel, (await engine.Translate("hi", source, target, TestContext.Current.CancellationToken)).Error!.Category);
    }

    [Fact]
    public async Task Catalogue_escapes_language_codes_in_the_request_url()
    {
        string? requested = null;
        var client = new HttpClient(new RoutingHandler(url =>
        {
            requested = url;
            return (HttpStatusCode.NotFound, "");
        }));

        await new XenovaModelCatalogue(client).FindSizeAsync(new LanguagePair("a/b", "c?d"), TestContext.Current.CancellationToken);

        Assert.Contains("opus-mt-a%2Fb-c%3Fd", requested);
    }

    [Fact]
    public async Task Translate_russian_to_korean_has_no_route()
    {
        var engine = Engine();

        var result = await engine.Translate("Привет", "ru", "ko", TestContext.Current.CancellationToken);

        Assert.Equal(EngineErrorCategory.NoModel, result.Error!.Category);
    }

    private LiteEngine Engine(
        ILiteModelCatalogue catalogueOverride,
        TimeSpan? timeout = null) =>
        new(
            folder,
            catalogueOverride,
            () =>
            {
                var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
                hosts.Add(host);
                return host;
            },
            path => new FakeTranslator(Path.GetFileName(path), null, null, null),
            timeout ?? TimeSpan.FromSeconds(30));

    private LiteEngine Engine(
        Action<ModelHost>? hostOut = null,
        Action<string>? onTranslate = null,
        Func<string, string>? output = null,
        Action<string>? onDispose = null,
        TimeSpan? timeout = null,
        bool loadFails = false)
    {
        return new LiteEngine(
            folder,
            catalogue,
            () =>
            {
                var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
                hosts.Add(host);
                hostOut?.Invoke(host);
                return host;
            },
            path => loadFails
                ? throw new IOException("cannot load")
                : new FakeTranslator(Path.GetFileName(path), onTranslate, output, onDispose),
            timeout ?? TimeSpan.FromSeconds(30));
    }

    private sealed class FakeCatalogue : ILiteModelCatalogue
    {
        public Dictionary<string, long> Sizes { get; } = [];

        public bool Fails { get; set; }

        public Task<long?> FindSizeAsync(LanguagePair pair, CancellationToken cancellation)
        {
            if (Fails)
            {
                throw new HttpRequestException("offline");
            }

            return Task.FromResult(Sizes.TryGetValue($"{pair.Source}-{pair.Target}", out var size) ? size : (long?)null);
        }
    }

    private sealed class FakeTranslator(string pair, Action<string>? onTranslate, Func<string, string>? output, Action<string>? onDispose)
        : ILitePairTranslator
    {
        public Action<string>? OnWarmUp { get; init; }

        public string Translate(string text)
        {
            if (text == LiteEngine.WarmUpLine)
            {
                OnWarmUp?.Invoke(pair);
                return text;
            }

            onTranslate?.Invoke(pair);
            return output is null ? $"{text}|{pair}" : output(text);
        }

        public void Dispose() => onDispose?.Invoke(pair);
    }

    private sealed class RecordingTranslator(List<string> lines) : ILitePairTranslator
    {
        public string Translate(string text)
        {
            lines.Add(text);
            return text;
        }

        public void Dispose()
        {
        }
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class ThrowingHandler(Func<Exception> exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw exception();
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
