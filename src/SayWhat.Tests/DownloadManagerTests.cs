using System.Net;
using System.Net.Http.Headers;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;
using SayWhat.Core.Storage;

namespace SayWhat.Tests;

public sealed class DownloadManagerTests : IDisposable
{
    private const string Url = "https://dl.fbaipublicfiles.com/fasttext/supervised-models/lid.176.ftz";
    private const string Item = "detector";

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-download-").FullName;
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeServer server = new();
    private readonly DiagnosticsLog diagnostics;
    private readonly StateDatabase state;
    private readonly List<DownloadManager> managers = [];
    private long freeSpace = long.MaxValue;

    public DownloadManagerTests()
    {
        diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30), clock);
        state = StateDatabase.Open(Path.Combine(root, "state.db"));
    }

    private string Destination => Path.Combine(root, "models", "lid.176.ftz");

    private string Partial => Destination + DownloadManager.PartialSuffix;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var manager in managers)
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Download_MovesTheCompleteFileIntoPlaceAndReportsProgressAndCompletion()
    {
        var content = Bytes(200_000, 1);
        server.Publish(Url, content, "\"v1\"");
        var manager = Manager();
        var progress = new List<DownloadProgress>();
        var completed = new List<DownloadResult>();
        manager.Progressed += progress.Add;
        manager.Completed += completed.Add;

        var result = await manager.DownloadAsync(Request(_ =>
        {
            Assert.Equal(content, File.ReadAllBytes(Destination));
            return Task.FromResult(true);
        }), Token);

        Assert.True(result.Succeeded);
        Assert.False(File.Exists(Partial));
        Assert.Equal(new DownloadProgress(Item, 0, content.Length), progress[0]);
        Assert.Equal(new DownloadProgress(Item, content.Length, content.Length), progress[^1]);
        Assert.Equal(progress.Select(p => p.BytesReceived).Order(), progress.Select(p => p.BytesReceived));
        Assert.Equal([result], completed);
    }

    [Theory]
    [InlineData("\"v1\"")]
    [InlineData(null)]
    public async Task Download_ResumesFromTheBytesAlreadyReceived(string? entityTag)
    {
        var content = Bytes(200_000, 1);
        server.Publish(Url, content, entityTag, entityTag is null ? clock.GetUtcNow().AddDays(-1) : null);
        server.CutAfter = 50_000;
        var interrupted = await Manager().DownloadAsync(Request(), Token);
        Assert.Equal(DownloadFailureCause.Network, interrupted.Failure);
        Assert.Equal(50_000, new FileInfo(Partial).Length);
        Assert.False(File.Exists(Destination));
        clock.Advance(DownloadManager.RetryInterval);

        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.True(result.Succeeded);
        Assert.Equal(50_000, server.Requests[^1].RangeFrom);
        Assert.Equal(content, File.ReadAllBytes(Destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Download_NeverJoinsBytesOfTwoVersions(bool serverHonoursIfRange)
    {
        server.Publish(Url, Bytes(200_000, 1), "\"v1\"");
        server.CutAfter = 50_000;
        await Manager().DownloadAsync(Request(), Token);
        var changed = Bytes(150_000, 2);
        server.Publish(Url, changed, "\"v2\"");
        server.IgnoreIfRange = !serverHonoursIfRange;
        clock.Advance(DownloadManager.RetryInterval);

        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.True(result.Succeeded);
        Assert.Equal(changed, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task Download_AcceptsAPartialFileThatAlreadyHoldsEveryByte()
    {
        var content = Bytes(1000, 1);
        server.Publish(Url, content, "\"v1\"");
        server.CutAfter = 1000;
        server.DeclaredExtra = 1;
        await Manager().DownloadAsync(Request(), Token);
        using (var connection = state.Connect())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE download_state SET total_size = 1000";
            command.ExecuteNonQuery();
        }

        server.DeclaredExtra = 0;
        clock.Advance(DownloadManager.RetryInterval);

        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.True(result.Succeeded);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(content, File.ReadAllBytes(Destination));
    }

    [Fact]
    public async Task Download_FetchesAllOfAFileThatHasNoVersionMarker()
    {
        server.Publish(Url, Bytes(200_000, 1), null);
        server.CutAfter = 50_000;
        await Manager().DownloadAsync(Request(), Token);
        clock.Advance(DownloadManager.RetryInterval);

        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.True(result.Succeeded);
        Assert.Null(server.Requests[^1].RangeFrom);
        Assert.Equal(200_000, new FileInfo(Destination).Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5000L)]
    public async Task Download_ThatDoesNotFitIsNotStartedAndItsCauseIsRecorded(long? expectedSize)
    {
        server.Publish(Url, Bytes(5000, 1), "\"v1\"");
        freeSpace = 4999;

        var result = await Manager().DownloadAsync(Request(expectedSize: expectedSize), Token);
        diagnostics.Flush();

        Assert.Equal(DownloadFailureCause.NoDiskSpace, result.Failure);
        Assert.Equal(expectedSize is null ? 1 : 0, server.Requests.Count);
        Assert.False(File.Exists(Partial));
        Assert.False(File.Exists(Destination));
        var recorded = File.ReadAllText(diagnostics.FilePath);
        Assert.Contains("NoDiskSpace", recorded, StringComparison.Ordinal);
        Assert.Contains("detector: needs 5000 bytes, free 4999", recorded, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_ThatFailsToLoadOnceIsFetchedFresh(bool checkThrows)
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        var checks = 0;

        var result = await Manager().DownloadAsync(Request(_ => (++checks, checkThrows) switch
        {
            (1, true) => throw new InvalidDataException("bad"),
            (1, false) => Task.FromResult(false),
            _ => Task.FromResult(true),
        }), Token);

        Assert.True(result.Succeeded);
        Assert.Equal([null, null], server.Requests.Select(r => r.RangeFrom));
        Assert.True(File.Exists(Destination));
    }

    [Fact]
    public async Task Download_ThatFailsToLoadTwiceFailsAndIsNotTriedAgainBeforeTheInterval()
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        var failed = new List<DownloadResult>();
        var manager = Manager();
        manager.Failed += failed.Add;

        var result = await manager.DownloadAsync(Request(_ => Task.FromResult(false)), Token);

        Assert.Equal(DownloadFailureCause.LoadFailed, result.Failure);
        Assert.Equal(clock.GetUtcNow() + DownloadManager.RetryInterval, result.RetryAt);
        Assert.Equal([result], failed);
        Assert.Equal(2, server.Requests.Count);
        Assert.False(File.Exists(Destination));

        clock.Advance(DownloadManager.RetryInterval - TimeSpan.FromSeconds(1));
        var restarted = Manager();
        var tooSoon = await restarted.DownloadAsync(Request(), Token);
        Assert.Equal(DownloadFailureCause.RetryTooSoon, tooSoon.Failure);
        Assert.Equal(result.RetryAt, tooSoon.RetryAt);
        Assert.Equal(result.RetryAt, restarted.RetryAt(Item));
        Assert.Equal(2, server.Requests.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(restarted.RetryAt(Item));
        Assert.True((await restarted.DownloadAsync(Request(), Token)).Succeeded);
    }

    [Theory]
    [InlineData("http://huggingface.co/Xenova/model")]
    [InlineData("https://example.test/model")]
    [InlineData("https://cdn.hf.co.example.test/model")]
    public async Task Download_RefusesASourceOutsideThePublishers(string url)
    {
        var result = await Manager().DownloadAsync(Request(url: url), Token);

        Assert.Equal(DownloadFailureCause.SourceRefused, result.Failure);
        Assert.Empty(server.Requests);
    }

    [Theory]
    [InlineData("https://us.aws.cdn.hf.co/blob", true)]
    [InlineData("/resolve-cache/blob", true)]
    [InlineData("https://example.test/blob", false)]
    [InlineData("http://us.aws.cdn.hf.co/blob", false)]
    public async Task Download_FollowsRedirectsOnlyToPublisherHosts(string location, bool allowed)
    {
        const string source = "https://huggingface.co/Xenova/opus-mt-ru-en/resolve/main/vocab.json";
        var target = new Uri(new Uri(source), location).AbsoluteUri;
        server.Redirect(source, location);
        server.Publish(target, Bytes(100, 1), "\"v1\"");

        var result = await Manager().DownloadAsync(Request(url: source), Token);

        Assert.Equal(allowed ? null : DownloadFailureCause.SourceRefused, result.Failure);
        Assert.Equal(allowed ? [source, target] : [source], server.Requests.Select(r => r.Url));
    }

    [Fact]
    public async Task Download_ReportsAnAnswerThatIsNotTheFile()
    {
        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.Equal(DownloadFailureCause.Network, result.Failure);
        Assert.Contains("404", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_OfSeveralFilesPlacesNoneUntilAllAreComplete()
    {
        const string second = "https://sde.evetech.net/tranquility/latest/types.jsonl";
        var firstPath = Path.Combine(root, "a");
        var secondPath = Path.Combine(root, "b");
        server.Publish(Url, Bytes(100, 1), "\"v1\"");
        var request = new DownloadRequest(
            "set",
            [new(new Uri(Url), firstPath), new(new Uri(second), secondPath)],
            _ => Task.FromResult(true),
            ExpectedSize: 300);

        Assert.False((await Manager().DownloadAsync(request, Token)).Succeeded);
        Assert.False(File.Exists(firstPath));

        server.Publish(second, Bytes(200, 2), "\"v2\"");
        clock.Advance(DownloadManager.RetryInterval);
        var progress = new List<DownloadProgress>();
        var manager = Manager();
        manager.Progressed += progress.Add;

        Assert.True((await manager.DownloadAsync(request, Token)).Succeeded);
        Assert.Equal(100, new FileInfo(firstPath).Length);
        Assert.Equal(200, new FileInfo(secondPath).Length);
        Assert.Equal(new DownloadProgress("set", 300, 300), progress[^1]);
    }

    [Fact]
    public async Task EstimateDuration_UsesTheMeasuredThroughput()
    {
        server.Publish(Url, Bytes(100_000, 1), "\"v1\"");
        server.OnRead = bytes => clock.Advance(TimeSpan.FromSeconds(bytes / 10_000.0));
        var manager = Manager();
        Assert.Null(manager.EstimateDuration(50_000));

        await manager.DownloadAsync(Request(), Token);

        Assert.Equal(10_000, manager.BytesPerSecond!.Value, 1.0);
        Assert.Equal(5, manager.EstimateDuration(50_000)!.Value.TotalSeconds, 0.01);
    }

    [Fact]
    public async Task Download_TwoRequestsForOneItemShareOneDownload()
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        var loading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = Manager();

        var first = manager.DownloadAsync(Request(_ => loading.Task), Token);
        var second = manager.DownloadAsync(Request(_ => loading.Task), Token);
        Assert.False(first.IsCompleted);
        loading.SetResult(true);

        Assert.Same(await first, await second);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Dispose_StopsADownloadWithoutRecordingAFailure()
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        var manager = Manager();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = manager.DownloadAsync(
            Request(async cancellation =>
            {
                checking.SetResult();
                await Task.Delay(Timeout.Infinite, cancellation);
                return true;
            }),
            Token);
        await checking.Task;

        await manager.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Null(Manager().RetryAt(Item));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_InterruptedInTheLoadCheckIsNotCompleteAndIsCheckedAgainWithoutFetching(bool checkReturns)
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        var folder = new ModelFolder(root, ["lid.176.ftz"]);
        var pair = new LanguagePair("de", "en");
        var destination = Path.Combine(folder.PathFor(pair), "lid.176.ftz");
        DownloadRequest RequestFor(Func<CancellationToken, Task<bool>> load) =>
            new(Item, [new(new Uri(Url), destination)], load);
        var manager = Manager();
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = manager.DownloadAsync(
            RequestFor(async cancellation =>
            {
                checking.SetResult();
                await Task.Delay(Timeout.Infinite, cancellation).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return checkReturns ? true : throw new OperationCanceledException(cancellation);
            }),
            Token);
        await checking.Task;
        await manager.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.False(folder.IsComplete(pair));

        var checks = 0;
        var result = await Manager().DownloadAsync(
            RequestFor(_ =>
            {
                checks++;
                Assert.Equal(Bytes(1000, 1), File.ReadAllBytes(destination));
                return Task.FromResult(true);
            }),
            Token);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal(1, checks);
        Assert.Equal(1000, server.Requests[^1].RangeFrom);
        Assert.True(folder.IsComplete(pair));
        Assert.Equal([destination], Directory.GetFiles(folder.PathFor(pair)));
    }

    [Fact]
    public async Task Download_WhoseLoadCheckCancelsItselfFailsAsALoadFailure()
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        var failed = new List<DownloadResult>();
        var manager = Manager();
        manager.Failed += failed.Add;

        var result = await manager.DownloadAsync(Request(_ => Task.FromException<bool>(new TaskCanceledException())), Token);
        diagnostics.Flush();

        Assert.Equal(DownloadFailureCause.LoadFailed, result.Failure);
        Assert.Equal([result], failed);
        Assert.Equal(2, server.Requests.Count);
        Assert.False(File.Exists(Destination));
        Assert.Equal(result.RetryAt, manager.RetryAt(Item));
        Assert.Contains("TaskCanceledException", File.ReadAllText(diagnostics.FilePath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Download_WhoseBodyStallsFailsAsANetworkFaultAndKeepsTheBytes()
    {
        server.Publish(Url, Bytes(200_000, 1), "\"v1\"");
        server.CutAfter = 50_000;
        server.Stalls = true;

        var result = await Manager(TimeSpan.FromMilliseconds(200))
            .DownloadAsync(Request(), Token)
            .WaitAsync(TimeSpan.FromSeconds(20), Token);

        Assert.Equal(DownloadFailureCause.Network, result.Failure);
        Assert.Equal(50_000, new FileInfo(Partial).Length);
        Assert.Equal(clock.GetUtcNow() + DownloadManager.RetryInterval, result.RetryAt);
    }

    [Fact]
    public async Task Download_ThatCannotBePlacedReportsAStorageFailure()
    {
        server.Publish(Url, Bytes(1000, 1), "\"v1\"");
        Directory.CreateDirectory(Destination);

        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.Equal(DownloadFailureCause.Storage, result.Failure);
        Assert.Equal(clock.GetUtcNow() + DownloadManager.RetryInterval, result.RetryAt);
    }

    [Fact]
    public async Task Download_StopsAfterTooManyRedirects()
    {
        server.Redirect(Url, Url);

        var result = await Manager().DownloadAsync(Request(), Token);

        Assert.Equal(DownloadFailureCause.Network, result.Failure);
        Assert.Contains("too many redirects", result.Detail, StringComparison.Ordinal);
        Assert.Equal(11, server.Requests.Count);
    }

    [Theory]
    [InlineData(3000, true)]
    [InlineData(2999, false)]
    public async Task Download_NeedsSpaceOnlyForTheBytesNotYetHeld(long available, bool fits)
    {
        server.Publish(Url, Bytes(5000, 1), "\"v1\"");
        server.CutAfter = 2000;
        await Manager().DownloadAsync(Request(expectedSize: 5000), Token);
        clock.Advance(DownloadManager.RetryInterval);
        freeSpace = available;

        var result = await Manager().DownloadAsync(Request(expectedSize: 5000), Token);

        Assert.Equal(fits ? null : DownloadFailureCause.NoDiskSpace, result.Failure);
        Assert.Equal(fits ? 2 : 1, server.Requests.Count);
    }

    [Theory]
    [InlineData(null, 7999, false)]
    [InlineData(null, 8000, true)]
    [InlineData(300L, 7999, false)]
    [InlineData(300L, 8000, true)]
    public async Task Download_WithARequiredSpaceChecksItAndKeepsItOutOfTheProgressTotal(
        long? expectedSize,
        long available,
        bool fits)
    {
        const string second = "https://dl.fbaipublicfiles.com/fasttext/second.bin";
        server.Publish(Url, Bytes(100, 1), "\"v1\"");
        server.Publish(second, Bytes(200, 2), "\"v2\"");
        freeSpace = available;
        var request = new DownloadRequest(
            "set",
            [new(new Uri(Url), Destination), new(new Uri(second), Destination + ".second")],
            _ => Task.FromResult(true),
            expectedSize,
            RequiredSpace: 8000);
        var progress = new List<DownloadProgress>();
        var manager = Manager();
        manager.Progressed += progress.Add;

        var result = await manager.DownloadAsync(request, Token);

        Assert.Equal(fits ? null : DownloadFailureCause.NoDiskSpace, result.Failure);
        Assert.Equal(fits ? 2 : 0, server.Requests.Count);
        Assert.All(progress, p => Assert.Equal(expectedSize, p.TotalBytes));
    }

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private DownloadManager Manager(TimeSpan? idleReadTimeout = null)
    {
        var manager = new DownloadManager(state, diagnostics, clock, server, _ => freeSpace, idleReadTimeout);
        managers.Add(manager);
        return manager;
    }

    private DownloadRequest Request(
        Func<CancellationToken, Task<bool>>? load = null,
        string url = Url,
        long? expectedSize = null) =>
        new(Item, [new(new Uri(url), Destination)], load ?? (_ => Task.FromResult(true)), expectedSize);

    private sealed record Sent(string Url, long? RangeFrom);

    private sealed record Published(byte[] Content, string? EntityTag, DateTimeOffset? Modified);

    private sealed class FakeServer : HttpMessageHandler
    {
        private readonly Dictionary<string, Published> files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> redirects = new(StringComparer.Ordinal);

        public List<Sent> Requests { get; } = [];

        public int? CutAfter { get; set; }

        public int DeclaredExtra { get; set; }

        public bool IgnoreIfRange { get; set; }

        public bool Stalls { get; set; }

        public Action<int>? OnRead { get; set; }

        public void Publish(string url, byte[] content, string? entityTag, DateTimeOffset? modified = null) =>
            files[url] = new Published(content, entityTag, modified);

        public void Redirect(string url, string location) => redirects[url] = location;

        protected override void Dispose(bool disposing)
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var from = request.Headers.Range?.Ranges.Single().From;
            Requests.Add(new Sent(url, from));
            if (redirects.TryGetValue(url, out var location))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
                return Task.FromResult(redirect);
            }

            if (!files.TryGetValue(url, out var file))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var condition = request.Headers.IfRange;
            var matches = IgnoreIfRange
                || (condition?.EntityTag is { } tag && tag.Tag == file.EntityTag)
                || (condition?.Date is { } date && date == file.Modified);
            var start = from is { } offset && matches ? offset : 0;
            var partial = from is not null && matches;
            HttpResponseMessage response;
            if (partial && start >= file.Content.Length)
            {
                response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(file.Content.Length);
            }
            else
            {
                var body = file.Content[(int)start..];
                var sent = CutAfter is { } cut ? body[..Math.Min(cut, body.Length)] : body;
                response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new StreamContent(new ServedStream(sent, CutAfter is not null, Stalls, OnRead)),
                };
                CutAfter = null;
                response.Content.Headers.ContentLength = body.Length + DeclaredExtra;
                if (partial)
                {
                    response.Content.Headers.ContentRange =
                        new ContentRangeHeaderValue(start, file.Content.Length - 1, file.Content.Length);
                }
            }

            if (file.EntityTag is not null)
            {
                response.Headers.ETag = new EntityTagHeaderValue(file.EntityTag);
            }

            response.Content.Headers.LastModified = file.Modified;
            return Task.FromResult(response);
        }
    }

    private sealed class ServedStream(byte[] content, bool breaks, bool stalls, Action<int>? onRead) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Read(buffer.Span);
            if (count == 0 && stalls)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (count == 0 && breaks)
            {
                throw new IOException("connection lost");
            }

            onRead?.Invoke(count);
            return count;
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => now.Ticks;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
