using System.Collections.Concurrent;
using System.Net;
using System.Text;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Engines.Lite;
using static SayWhat.Tests.LiteTestSupport;

namespace SayWhat.Tests;

public sealed partial class LiteEngineTests
{
    private const int FileSize = 64;

    private static long PairSize => (long)FileSize * LiteEngine.RequiredFiles.Count;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Prepare_downloads_a_missing_pair_and_reports_it_pending_then_ready()
    {
        await using var fixture = new DownloadFixture(root);
        fixture.Publisher.Publish("de-en");
        var engine = fixture.Launch();

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));

        Assert.Equal(PairSize, pending.SizeBytes);
        Assert.IsType<PrepareResult.Ready>(await pending.Completion!);
        Assert.IsType<PrepareResult.Ready>(await engine.Prepare("de", "en", Token));
        Assert.Equal("hallo|de-en", (await engine.Translate("hallo", "de", "en", Token)).Text);
        Assert.NotNull(fixture.Services.Inventory.Find("lite/de-en"));
        Assert.Equal(fixture.Loaded, fixture.Disposed + 1);
    }

    [Fact]
    public async Task Prepare_downloads_both_missing_halves_of_a_pivot()
    {
        await using var fixture = new DownloadFixture(root);
        fixture.Publisher.Publish("de-en");
        fixture.Publisher.Publish("en-ru");
        var engine = fixture.Launch();

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "ru", Token));

        Assert.Equal(2 * PairSize, pending.SizeBytes);
        Assert.IsType<PrepareResult.Ready>(await pending.Completion!);
        Assert.Equal("hallo|de-en|en-ru", (await engine.Translate("hallo", "de", "ru", Token)).Text);
    }

    [Theory]
    [InlineData("en-ru", "de-en")]
    [InlineData("de-en", "en-ru")]
    public async Task A_pivot_with_either_half_unpublished_is_recorded_as_no_model(string published, string unpublished)
    {
        await using var fixture = new DownloadFixture(root);
        fixture.Publisher.Publish(published);
        var engine = fixture.Launch();

        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "ru", Token));
        var asked = fixture.Publisher.Requests.Count;

        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "ru", Token));
        Assert.Equal(EngineErrorCategory.NoModel, (await engine.Translate("hallo", "de", "ru", Token)).Error!.Category);
        Assert.Equal(asked, fixture.Publisher.Requests.Count);
        var codes = unpublished.Split('-');
        Assert.True(fixture.Services.NoModelPairs.IsSkipped(new LanguagePair(codes[0], codes[1])));
    }

    [Fact]
    public async Task A_pair_with_no_model_is_checked_again_only_at_a_launch_after_the_recheck_gap()
    {
        await using var fixture = new DownloadFixture(root);
        var engine = fixture.Launch();
        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "en", Token));
        Assert.Single(fixture.Publisher.Requests);

        fixture.Clock.Advance(TimeSpan.FromDays(2));
        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "en", Token));
        Assert.Single(fixture.Publisher.Requests);

        engine = fixture.Launch();
        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "en", Token));
        Assert.Equal(2, fixture.Publisher.Requests.Count);

        fixture.Publisher.Publish("de-en");
        fixture.Clock.Advance(TimeSpan.FromHours(23));
        engine = fixture.Launch();
        Assert.IsType<PrepareResult.NoModel>(await engine.Prepare("de", "en", Token));
        Assert.Equal(2, fixture.Publisher.Requests.Count);

        fixture.Clock.Advance(TimeSpan.FromHours(1));
        engine = fixture.Launch();
        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));
        Assert.IsType<PrepareResult.Ready>(await pending.Completion!);
        Assert.False(fixture.Services.NoModelPairs.IsSkipped(new LanguagePair("de", "en")));
    }

    [Fact]
    public async Task A_failed_download_is_unavailable_until_the_retry_interval_has_passed()
    {
        await using var fixture = new DownloadFixture(root);
        fixture.Publisher.Publish("de-en");
        fixture.Publisher.FailFiles = true;
        var engine = fixture.Launch();

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));
        Assert.IsType<PrepareResult.Unavailable>(await pending.Completion!);
        Assert.IsType<PrepareResult.Unavailable>(await engine.Prepare("de", "en", Token));
        Assert.Equal(EngineErrorCategory.Unavailable, (await engine.Translate("hi", "de", "en", Token)).Error!.Category);

        fixture.Publisher.FailFiles = false;
        fixture.Clock.Advance(DownloadManager.RetryInterval);
        var retried = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));
        Assert.IsType<PrepareResult.Ready>(await retried.Completion!);
    }

    [Fact]
    public async Task A_full_disk_is_unavailable()
    {
        await using var fixture = new DownloadFixture(root) { FreeSpace = 1 };
        fixture.Publisher.Publish("de-en");
        var engine = fixture.Launch();

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));

        var failed = Assert.IsType<PrepareResult.Unavailable>(await pending.Completion!);
        Assert.StartsWith(nameof(DownloadFailureCause.NoDiskSpace), failed.Detail, StringComparison.Ordinal);
        Assert.IsType<PrepareResult.Unavailable>(await engine.Prepare("de", "en", Token));
    }

    [Fact]
    public async Task A_failed_catalogue_check_is_unavailable_from_prepare_and_translate()
    {
        await using var fixture = new DownloadFixture(root);
        fixture.Publisher.FailListing = true;
        var engine = fixture.Launch();

        Assert.IsType<PrepareResult.Unavailable>(await engine.Prepare("de", "en", Token));
        Assert.Equal(EngineErrorCategory.Unavailable, (await engine.Translate("hi", "de", "en", Token)).Error!.Category);
        Assert.False(fixture.Services.NoModelPairs.IsSkipped(new LanguagePair("de", "en")));
    }

    [Fact]
    public async Task A_failed_direct_check_uses_an_installed_pivot_and_records_nothing()
    {
        await using var fixture = new DownloadFixture(root);
        fixture.Publisher.FailListing = true;
        Install(root, "de-en");
        Install(root, "en-ru");
        var engine = fixture.Launch();

        Assert.IsType<PrepareResult.Ready>(await engine.Prepare("de", "ru", Token));
        Assert.Equal("hallo|de-en|en-ru", (await engine.Translate("hallo", "de", "ru", Token)).Text);
        Assert.False(fixture.Services.NoModelPairs.IsSkipped(new LanguagePair("de", "ru")));
    }

    [Fact]
    public async Task A_downloaded_pair_is_load_checked_only_when_no_model_is_loading()
    {
        using var loading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var checkedPair = new ManualResetEventSlim();
        await using var fixture = new DownloadFixture(root)
        {
            OnLoad = pair =>
            {
                if (pair == "fr-en")
                {
                    loading.Set();
                    release.Wait(TimeSpan.FromSeconds(60));
                }
                else
                {
                    checkedPair.Set();
                }
            },
        };
        fixture.Publisher.Publish("de-en");
        Install(root, "fr-en");
        var engine = fixture.Launch();
        var translation = engine.Translate("salut", "fr", "en", Token);
        Assert.True(loading.Wait(TimeSpan.FromSeconds(30), Token));

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));
        var checkedDuringLoad = checkedPair.Wait(TimeSpan.FromSeconds(3), Token);
        release.Set();

        Assert.IsType<PrepareResult.Ready>(await pending.Completion!);
        Assert.True((await translation).IsSuccess);
        Assert.False(checkedDuringLoad);
        Assert.True(checkedPair.IsSet);
    }

    [Fact]
    public async Task Files_that_do_not_load_are_released_and_deleted_and_reported_unavailable()
    {
        await using var fixture = new DownloadFixture(root) { LoadFails = true };
        fixture.Publisher.Publish("de-en");
        var engine = fixture.Launch();

        var pending = Assert.IsType<PrepareResult.NeedsDownload>(await engine.Prepare("de", "en", Token));

        Assert.IsType<PrepareResult.Unavailable>(await pending.Completion!);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "lite", "de-en"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_timed_out_translation_stops_its_inference()
    {
        Install(root, "de-en");
        using var stopped = new ManualResetEventSlim();
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => host,
            _ => new CancellableTranslator(stopped),
            TimeSpan.FromMilliseconds(200));
        await engine.Translate("load", "de", "en", Token);
        await UntilLoaded(host, "lite/de-en");

        var result = await engine.Translate(CancellableTranslator.BlockingLine, "de", "en", Token);

        Assert.Equal(EngineErrorCategory.Timeout, result.Error!.Category);
        Assert.True(stopped.Wait(TimeSpan.FromSeconds(30), Token));
    }

    private static async Task UntilLoaded(ModelHost host, string key)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        while (!host.LoadedKeys.Contains(key) || host.IsLoading(key))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(10), limit.Token);
        }
    }

    [Fact]
    public async Task Using_a_pair_marks_its_last_used_date()
    {
        await using var fixture = new DownloadFixture(root);
        Install(root, "de-en");
        Install(root, "en-ru");
        var engine = fixture.Launch();
        fixture.Services.Inventory.AddLitePair(new LanguagePair("de", "en"));
        fixture.Clock.Advance(TimeSpan.FromDays(10));

        await engine.Translate("hallo", "de", "ru", Token);

        var today = DateOnly.FromDateTime(fixture.Clock.GetLocalNow().DateTime);
        Assert.Equal(today, fixture.Services.Inventory.Find("lite/de-en")!.LastUsed);
        Assert.Equal(today, fixture.Services.Inventory.Find("lite/en-ru")!.LastUsed);
    }

    private sealed class CancellableTranslator(ManualResetEventSlim stopped) : ILitePairTranslator
    {
        public const string BlockingLine = "hi";

        public string Translate(string text) => throw new InvalidOperationException("called without a token");

        public string Translate(string text, CancellationToken cancellation)
        {
            if (text != BlockingLine)
            {
                return text;
            }

            cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            if (cancellation.IsCancellationRequested)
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

    private sealed class CountedTranslator(string pair, Action disposed) : ILitePairTranslator
    {
        public string Translate(string text) => $"{text}|{pair}";

        public void Dispose() => disposed();
    }

    private sealed class MovableClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class Publisher : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, byte> published = new();

        public ConcurrentQueue<string> Requests { get; } = new();

        public bool FailFiles { get; set; }

        public bool FailListing { get; set; }

        public void Publish(string pair) => published[pair] = 0;

        protected override void Dispose(bool disposing)
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Enqueue(url);
            var listing = url.Contains("/api/models/", StringComparison.Ordinal);
            if (listing ? FailListing : FailFiles)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (!published.Keys.Any(pair => url.Contains($"opus-mt-{pair}", StringComparison.Ordinal)))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = listing
                    ? new StringContent(ListingJson(FileSize), Encoding.UTF8, "application/json")
                    : new ByteArrayContent(new byte[FileSize]),
            });
        }
    }

    private sealed class DownloadFixture(string root) : IAsyncDisposable
    {
        private readonly List<ModelServices> launches = [];
        private readonly List<ModelHost> hosts = [];
        private readonly List<DiagnosticsLog> logs = [];
        private int loaded;
        private int disposed;

        public Publisher Publisher { get; } = new();

        public MovableClock Clock { get; } = new();

        public long FreeSpace { get; init; } = long.MaxValue;

        public bool LoadFails { get; init; }

        public Action<string>? OnLoad { get; init; }

        public int Loaded => loaded;

        public int Disposed => disposed;

        public ModelServices Services => launches[^1];

        public LiteEngine Launch()
        {
            Directory.CreateDirectory(root);
            var diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30));
            logs.Add(diagnostics);
            var state = StateDatabase.Open(Path.Combine(root, "state.db"));
            var services = new ModelServices(
                new ModelFolder(root, LiteEngine.RequiredFiles),
                state,
                diagnostics,
                new DownloadManager(state, diagnostics, Clock, Publisher, _ => FreeSpace),
                new XenovaModelCatalogue(new HttpClient(Publisher, disposeHandler: false)),
                _ => true,
                Clock);
            launches.Add(services);
            var host = new ModelHost(TimeSpan.FromDays(365), 500L * 1024 * 1024, TimeProvider.System);
            hosts.Add(host);
            return new LiteEngine(
                services.Folder,
                services.Catalogue,
                () => host,
                path =>
                {
                    if (LoadFails)
                    {
                        throw new IOException("cannot load");
                    }

                    OnLoad?.Invoke(Path.GetFileName(path));
                    Interlocked.Increment(ref loaded);
                    return new CountedTranslator(Path.GetFileName(path), () => Interlocked.Increment(ref disposed));
                },
                TimeSpan.FromSeconds(30),
                services.LiteSupport);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var host in hosts)
            {
                host.Dispose();
            }

            foreach (var services in launches)
            {
                await services.DisposeAsync();
            }

            foreach (var log in logs)
            {
                log.Flush();
            }
        }
    }
}
