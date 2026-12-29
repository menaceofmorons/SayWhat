using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Engines.Lite;

namespace SayWhat.Tests;

public sealed class ModelServicesIntegrationTests : IAsyncDisposable
{
    private const string DetectorUrl = "https://dl.fbaipublicfiles.com/fasttext/supervised-models/lid.176.ftz";
    private const string SdeUrl = "https://sde.evetech.net/tranquility/latest/";
    private const string ListingUrl = "https://huggingface.co/api/models/Xenova/opus-mt-de-en?blobs=true";
    private const string PairUrl = "https://huggingface.co/Xenova/opus-mt-de-en/resolve/main/";
    private const int FileSize = 4096;

    private static readonly LanguagePair Pair = new("de", "en");
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-model-services-").FullName;
    private readonly PublisherStub publisher = new();
    private readonly List<IAsyncDisposable> disposables = [];
    private readonly DiagnosticsLog diagnostics;
    private readonly StateDatabase state;

    public ModelServicesIntegrationTests()
    {
        diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30));
        state = StateDatabase.Open(Path.Combine(root, "state.db"));
        PublishAll();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string ModelRoot => Path.Combine(root, "models");

    private static long PairSize => (long)FileSize * LiteEngine.RequiredFiles.Count;

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            await disposable.DisposeAsync();
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task EmptyFolder_GetsReferenceDataDetectorAndAPairThatTheEngineThenUses()
    {
        var services = Compose();
        var progress = new ConcurrentQueue<DownloadProgress>();
        services.Downloads.Progressed += progress.Enqueue;
        using var host = new ModelHost(TimeSpan.FromMinutes(10), 500L * 1024 * 1024, TimeProvider.System);
        IEngine engine = new LiteEngine(
            services.Folder,
            services.Catalogue,
            () => host,
            _ => new EchoTranslator(),
            TimeSpan.FromSeconds(30));
        var ready = WhenReady(services);

        services.Start();
        await ready;
        var prepared = await engine.Prepare("de", "en", Token);
        var result = await services.Pairs.DownloadAsync(Pair, _ => Task.FromResult(true), Token);

        Assert.Equal(PairSize, Assert.IsType<PrepareResult.NeedsDownload>(prepared).SizeBytes);
        Assert.True(result!.Succeeded, result.Detail);
        Assert.IsType<PrepareResult.Ready>(await engine.Prepare("de", "en", Token));
        Assert.Equal("hallo", (await engine.Translate("hallo", "de", "en", Token)).Text);
        Assert.Equal("4242", new ReferenceDatabase(services.Folder.ReferenceDatabasePath).SdeVersion);
        Assert.Equal(
            [ModelItem.DetectorId, ModelItem.LitePairId(Pair), ModelItem.ReferenceDataId],
            services.Inventory.Items().Select(item => item.Id));
        Assert.Contains(progress, p => p.ItemId == ModelItem.DetectorId && p.BytesReceived > 0);
        Assert.Contains(progress, p => p.ItemId == ModelItem.ReferenceDataId && p.BytesReceived > 0);
        Assert.Contains(progress, p => p.ItemId == ModelItem.LitePairId(Pair) && p.TotalBytes == PairSize);
        Assert.Single(publisher.Requests, request => request.Url == ListingUrl);
        Assert.All(publisher.Requests, request => Assert.True(DownloadSources.IsAllowed(new Uri(request.Url)), request.Url));
    }

    [Fact]
    public async Task InterruptedPairDownload_ResumesInTheNextLaunchWithoutFetchingTheOtherItemsAgain()
    {
        var encoderUrl = PairUrl + LiteEngine.EncoderFile;
        publisher.StallHalfway = encoderUrl;
        var first = Compose();
        var ready = WhenReady(first);
        first.Start();
        await ready;
        var interrupted = first.Pairs.DownloadAsync(Pair, _ => Task.FromResult(true), Token);
        await publisher.Stalled.WaitAsync(Patience, Token);

        await first.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);
        Assert.False(first.Folder.IsComplete(Pair));
        publisher.StallHalfway = null;
        publisher.Requests.Clear();

        var second = Compose();
        second.Start();
        var result = await second.Pairs.DownloadAsync(Pair, _ => Task.FromResult(true), Token);

        Assert.True(result!.Succeeded, result.Detail);
        Assert.True(second.ReferenceData.Readiness.IsReady);
        Assert.Equal(PairSize, second.Folder.SizeOf(Pair));
        Assert.Contains(publisher.Requests, request => request.Url == encoderUrl && request.From == FileSize / 2);
        Assert.DoesNotContain(publisher.Requests, request => request.Url == DetectorUrl || request.Url.StartsWith(SdeUrl, StringComparison.Ordinal));
        Assert.NotNull(second.Inventory.Find(ModelItem.LitePairId(Pair)));
    }

    [Fact]
    public async Task Create_FromSettingsAdoptsTheFilesAlreadyInTheModelFolder()
    {
        var settings = SettingsDefaults.FirstRun("en", root, root, ModelRoot).General;
        LiteTestSupport.Install(settings.ModelFolder, "de-en");
        File.WriteAllBytes(Path.Combine(settings.ModelFolder, ModelFolder.DetectorFile), [1]);
        File.WriteAllBytes(Path.Combine(settings.ModelFolder, ModelFolder.ReferenceDatabaseFile), [1]);
        var services = ModelServices.Create(settings, state, diagnostics, _ => true);
        disposables.Add(services);

        services.Start();
        var result = await services.Pairs.DownloadAsync(Pair, _ => Task.FromResult(true), Token);

        Assert.True(services.ReferenceData.Readiness.IsReady);
        Assert.True(result!.Succeeded);
        Assert.Equal(
            [ModelItem.DetectorId, ModelItem.LitePairId(Pair), ModelItem.ReferenceDataId],
            services.Inventory.Items().Select(item => item.Id));
    }

    private ModelServices Compose()
    {
        Directory.CreateDirectory(ModelRoot);
        var client = new HttpClient(publisher, disposeHandler: false);
        var services = new ModelServices(
            new ModelFolder(ModelRoot, LiteEngine.RequiredFiles),
            state,
            diagnostics,
            new DownloadManager(state, diagnostics, TimeProvider.System, publisher, _ => long.MaxValue),
            new XenovaModelCatalogue(client),
            _ => true);
        disposables.Add(services);
        return services;
    }

    private static Task WhenReady(ModelServices services)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        services.ReferenceData.ReadinessChanged += readiness =>
        {
            if (readiness.IsReady)
            {
                ready.TrySetResult();
            }
        };
        return ready.Task.WaitAsync(Patience, Token);
    }

    private void PublishAll()
    {
        var sde = SyntheticSde.Create(120, 5000);
        foreach (var table in new[] { SdeTables.Build, SdeTables.Groups, SdeTables.Types, SdeTables.SolarSystems, SdeTables.Languages })
        {
            using var content = new MemoryStream();
            using (var stream = sde.Open(table))
            {
                stream.CopyTo(content);
            }

            publisher.Files[SdeUrl + table + ".jsonl"] = content.ToArray();
        }

        publisher.Files[DetectorUrl] = [1, 2, 3, 4];
        publisher.Files[ListingUrl] = Encoding.UTF8.GetBytes(LiteTestSupport.ListingJson(FileSize));
        foreach (var file in LiteEngine.RequiredFiles)
        {
            publisher.Files[PairUrl + file] = new byte[FileSize];
        }
    }

    private sealed class EchoTranslator : ILitePairTranslator
    {
        public string Translate(string text) => text;

        public void Dispose()
        {
        }
    }

    private sealed record Sent(string Url, long? From);

    private sealed class PublisherStub : HttpMessageHandler
    {
        private const string EntityTag = "\"v1\"";

        private readonly TaskCompletionSource stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentDictionary<string, byte[]> Files { get; } = new();

        public ConcurrentQueue<Sent> Requests { get; } = new();

        public string? StallHalfway { get; set; }

        public Task Stalled => stalled.Task;

        protected override void Dispose(bool disposing)
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var from = request.Headers.Range?.Ranges.Single().From;
            Requests.Enqueue(new Sent(url, from));
            if (!Files.TryGetValue(url, out var content))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var start = (int)(from ?? 0);
            HttpResponseMessage response;
            if (from is not null && start >= content.Length)
            {
                response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(content.Length);
            }
            else
            {
                var body = content[start..];
                response = new HttpResponseMessage(from is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                {
                    Content = url == StallHalfway
                        ? new StreamContent(new StallingStream(body[..(body.Length / 2)], stalled))
                        : new ByteArrayContent(body),
                };
                response.Content.Headers.ContentLength = body.Length;
                if (from is not null)
                {
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, content.Length - 1, content.Length);
                }
            }

            response.Headers.ETag = new EntityTagHeaderValue(EntityTag);
            return Task.FromResult(response);
        }
    }

    private sealed class StallingStream(byte[] content, TaskCompletionSource stalled) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Read(buffer.Span);
            if (count == 0)
            {
                stalled.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return count;
        }
    }
}
