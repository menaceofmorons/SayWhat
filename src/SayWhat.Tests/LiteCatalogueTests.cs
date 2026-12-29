using System.Net;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;
using SayWhat.Core.Storage;
using SayWhat.Engines.Lite;

namespace SayWhat.Tests;

public sealed class LiteCatalogueTests : IDisposable
{
    private const long FileSize = 100;

    private static readonly LanguagePair Pair = new("de", "en");

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-catalogue-").FullName;
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly FakePublisher publisher = new();
    private readonly FileServer server = new();
    private readonly DiagnosticsLog diagnostics;
    private readonly ModelFolder folder;
    private readonly ModelInventory inventory;
    private readonly LiteCatalogue catalogue;
    private readonly DownloadManager downloads;

    public LiteCatalogueTests()
    {
        diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30), clock);
        var state = StateDatabase.Open(Path.Combine(root, "state.db"));
        folder = new ModelFolder(Path.Combine(root, "models"), LiteEngine.RequiredFiles);
        inventory = new ModelInventory(state, folder, clock);
        catalogue = new LiteCatalogue(publisher, diagnostics, clock);
        downloads = new DownloadManager(state, diagnostics, clock, server, _ => long.MaxValue);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string ItemId => ModelItem.LitePairId(Pair);

    public void Dispose()
    {
        downloads.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Catalogue_IsAskedOncePerPairAcrossConcurrentCallers()
    {
        publisher.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callers = Enumerable.Range(0, 20).Select(_ => catalogue.FindSizeAsync(Pair, Token)).ToArray();
        publisher.Hold.SetResult();

        var sizes = await Task.WhenAll(callers);
        var later = await catalogue.FindSizeAsync(Pair, Token);
        await catalogue.FindSizeAsync(new LanguagePair("fr", "en"), Token);

        Assert.All(sizes, size => Assert.Equal(publisher.Size, size));
        Assert.Equal(publisher.Size, later);
        Assert.Equal([Pair, new LanguagePair("fr", "en")], publisher.Asked);
    }

    [Fact]
    public async Task Catalogue_IsAskedOncePerPairAcrossManyEngineLines()
    {
        publisher.Size = null;
        var engine = new LiteEngine(
            folder,
            catalogue,
            () => new ModelHost(TimeSpan.FromMinutes(10), 1, clock),
            _ => throw new InvalidOperationException("nothing to load"),
            TimeSpan.FromSeconds(30));

        for (var line = 0; line < 10; line++)
        {
            await engine.Translate("hallo", "de", "fr", Token);
        }

        Assert.Equal(
            [new LanguagePair("de", "fr"), new LanguagePair("de", "en"), new LanguagePair("en", "fr")],
            publisher.Asked);
    }

    [Fact]
    public async Task Catalogue_CachesTheNoModelAnswerForTheLaunch()
    {
        publisher.Size = null;
        Assert.Null(await catalogue.FindSizeAsync(Pair, Token));
        clock.Advance(TimeSpan.FromDays(2));

        Assert.Null(await catalogue.FindSizeAsync(Pair, Token));

        Assert.Single(publisher.Asked);
    }

    [Fact]
    public async Task Catalogue_DoesNotRepeatAFailedRequestBeforeTheRetryInterval()
    {
        publisher.Failing = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => catalogue.FindSizeAsync(Pair, Token));
        clock.Advance(DownloadManager.RetryInterval - TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<HttpRequestException>(() => catalogue.FindSizeAsync(Pair, Token));
        Assert.Single(publisher.Asked);

        publisher.Failing = false;
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(publisher.Size, await catalogue.FindSizeAsync(Pair, Token));
        Assert.Equal(2, publisher.Asked.Count);
    }

    [Fact]
    public async Task Catalogue_KeepsTheRequestWhenOneCallerStopsWaiting()
    {
        publisher.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var abandoned = catalogue.FindSizeAsync(Pair, stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        publisher.Hold.SetResult();

        Assert.Equal(publisher.Size, await catalogue.FindSizeAsync(Pair, Token));
        Assert.Single(publisher.Asked);
    }

    [Fact]
    public async Task PairDownload_FetchesEveryFileAsOneItemAndRecordsIt()
    {
        var progress = new List<DownloadProgress>();
        var completed = new List<DownloadResult>();
        downloads.Progressed += progress.Add;
        downloads.Completed += completed.Add;

        var result = await Downloader().DownloadAsync(Pair, _ =>
        {
            Assert.Null(inventory.Find(ItemId));
            return Task.FromResult(true);
        }, Token);

        Assert.True(result!.Succeeded);
        Assert.Equal(
            LiteEngine.RequiredFiles.Select(file => $"https://huggingface.co/Xenova/opus-mt-de-en/resolve/main/{file}"),
            server.Requests);
        Assert.True(folder.IsComplete(Pair));
        Assert.Equal(publisher.Size, inventory.Find(ItemId)!.SizeBytes);
        Assert.All(progress, p => Assert.Equal((ItemId, publisher.Size), (p.ItemId, p.TotalBytes)));
        Assert.Equal(publisher.Size, progress[^1].BytesReceived);
        Assert.Equal([result], completed);
    }

    [Fact]
    public async Task PairDownload_PartlyFailedIsNotRecorded()
    {
        server.Missing = LiteEngine.DecoderFile;
        var failed = new List<DownloadResult>();
        downloads.Failed += failed.Add;

        var result = await Downloader().DownloadAsync(Pair, _ => Task.FromResult(true), Token);

        Assert.Equal(DownloadFailureCause.Network, result!.Failure);
        Assert.Equal(ItemId, Assert.Single(failed).ItemId);
        Assert.False(folder.IsComplete(Pair));
        Assert.Empty(inventory.Items());
    }

    [Fact]
    public async Task PairDownload_ThatDoesNotLoadIsNotRecorded()
    {
        var result = await Downloader().DownloadAsync(Pair, _ => Task.FromResult(false), Token);

        Assert.Equal(DownloadFailureCause.LoadFailed, result!.Failure);
        Assert.Empty(inventory.Items());
    }

    [Fact]
    public async Task PairDownload_IsRecordedWhenTheCallerStopsWaiting()
    {
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloader = Downloader();
        using var stop = new CancellationTokenSource();
        var abandoned = downloader.DownloadAsync(Pair, _ =>
        {
            checking.SetResult();
            return release.Task;
        }, stop.Token);
        await checking.Task.WaitAsync(Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        var second = downloader.DownloadAsync(Pair, _ => Task.FromResult(true), Token);
        Assert.False(second.IsCompleted);

        release.SetResult(true);

        Assert.True((await second)!.Succeeded);
        Assert.NotNull(inventory.Find(ItemId));
        Assert.Equal(LiteEngine.RequiredFiles.Count, server.Requests.Count);
    }

    [Fact]
    public async Task PairDownload_OfAPairOnDiskSendsNoRequest()
    {
        LiteTestSupport.Install(folder.Root, "de-en");

        var result = await Downloader().DownloadAsync(Pair, _ => Task.FromResult(true), Token);

        Assert.True(result!.Succeeded);
        Assert.NotNull(inventory.Find(ItemId));
        Assert.Empty(publisher.Asked);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task PairDownload_WithNoPublishedModelReturnsNothing()
    {
        publisher.Size = null;

        Assert.Null(await Downloader().DownloadAsync(Pair, _ => Task.FromResult(true), Token));

        Assert.Empty(server.Requests);
        Assert.Empty(inventory.Items());
    }

    [Fact]
    public async Task PairDownload_WithAFailedCatalogueCheckFailsWithoutDownloading()
    {
        publisher.Failing = true;

        var result = await Downloader().DownloadAsync(Pair, _ => Task.FromResult(true), Token);

        Assert.Equal((ItemId, DownloadFailureCause.Network), (result!.ItemId, result.Failure));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task PairDownload_InterruptedInTheLoadCheckIsNotAdoptedAndIsCheckedAgain()
    {
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = Downloader().DownloadAsync(Pair, async cancellation =>
        {
            checking.SetResult();
            await Task.Delay(Timeout.Infinite, cancellation);
            return true;
        }, Token);
        await checking.Task.WaitAsync(Token);
        await downloads.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);

        inventory.Reconcile();

        Assert.False(folder.IsComplete(Pair));
        Assert.Empty(inventory.Items());
        await using var next = new DownloadManager(StateDatabase.Open(Path.Combine(root, "state.db")), diagnostics, clock, server, _ => long.MaxValue);
        var checks = 0;
        var result = await new LitePairDownloader(next, catalogue, folder, inventory).DownloadAsync(Pair, _ =>
        {
            checks++;
            return Task.FromResult(false);
        }, Token);
        Assert.Equal(DownloadFailureCause.LoadFailed, result!.Failure);
        Assert.Equal(2, checks);
        Assert.Empty(inventory.Items());
    }

    private LitePairDownloader Downloader() => new(downloads, catalogue, folder, inventory);

    private sealed class FakePublisher : ILiteModelCatalogue
    {
        public List<LanguagePair> Asked { get; } = [];

        public long? Size { get; set; } = FileSize * LiteEngine.RequiredFiles.Count;

        public bool Failing { get; set; }

        public TaskCompletionSource? Hold { get; set; }

        public async Task<long?> FindSizeAsync(LanguagePair pair, CancellationToken cancellation)
        {
            lock (Asked)
            {
                Asked.Add(pair);
            }

            if (Hold is not null)
            {
                await Hold.Task;
            }

            return Failing ? throw new HttpRequestException("offline") : Size;
        }
    }

    private sealed class FileServer : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public string? Missing { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Add(url);
            return Task.FromResult(Missing is not null && url.EndsWith(Missing, StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[FileSize]) });
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
