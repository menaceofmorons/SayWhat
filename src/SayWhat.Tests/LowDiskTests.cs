using System.Collections.Concurrent;
using System.Net;
using Microsoft.Data.Sqlite;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Sessions;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Tests.LogIngest;

namespace SayWhat.Tests;

[Collection(SerialTimingCollection.Name)]
public sealed class LowDiskTests : IDisposable
{
    private const string FirstUrl = "https://dl.fbaipublicfiles.com/first";
    private const string SecondUrl = "https://huggingface.co/second";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-disk-").FullName;
    private readonly FakeServer server = new();
    private readonly DiagnosticsLog diagnostics;
    private long freeSpace = long.MaxValue;

    public LowDiskTests() =>
        diagnostics = new DiagnosticsLog(Path.Combine(root, "diagnostics"), TimeSpan.FromDays(30));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        diagnostics.Flush();
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task ADownloadThatDoesNotFitSetsTheFlagAndNothingElseStarts()
    {
        await using var downloads = Downloads();
        var changes = new List<bool>();
        downloads.LowDiskChanged += changes.Add;
        freeSpace = 10;

        var first = await downloads.DownloadAsync(Request("first", FirstUrl), Token);
        freeSpace = long.MaxValue;
        var second = await downloads.DownloadAsync(Request("second", SecondUrl), Token);
        diagnostics.Flush();

        Assert.True(downloads.LowDisk);
        Assert.Equal(DownloadFailureCause.NoDiskSpace, first.Failure);
        Assert.Equal(DownloadFailureCause.NoDiskSpace, second.Failure);
        Assert.Empty(server.Requests);
        Assert.NotNull(downloads.RetryAt("second"));
        Assert.Equal([true], changes);
        Assert.Contains("first: needs 100 bytes, free 10", File.ReadAllText(diagnostics.FilePath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(nameof(DiskFull.DiskFull))]
    [InlineData(nameof(DiskFull.HandleDiskFull))]
    [InlineData(nameof(DiskFull.StateDatabaseFull))]
    public async Task ADiskThatFillsDuringATransferSetsTheFlagAndRetryDownloadsAtOnce(string fault)
    {
        var full = true;
        await using var downloads = Downloads((path, mode) =>
            full ? new FailingStream(path, mode, Fault(Enum.Parse<DiskFull>(fault))) : new FileStream(path, mode));

        var failed = await downloads.DownloadAsync(Request("first", FirstUrl), Token);
        diagnostics.Flush();

        Assert.Equal(DownloadFailureCause.NoDiskSpace, failed.Failure);
        Assert.True(downloads.LowDisk);
        Assert.Contains("first: disk full, free ", File.ReadAllText(diagnostics.FilePath), StringComparison.Ordinal);
        full = false;
        downloads.ClearLowDisk();
        var retried = await downloads.DownloadAsync(Request("first", FirstUrl), Token);
        Assert.True(retried.Succeeded, $"{retried.Failure}: {retried.Detail}");
    }

    [Fact]
    public async Task AnotherWriteFailureDoesNotSetTheFlag()
    {
        await using var downloads = Downloads((path, mode) =>
            new FailingStream(path, mode, new IOException("sharing violation", unchecked((int)0x80070020))));

        var failed = await downloads.DownloadAsync(Request("first", FirstUrl), Token);

        Assert.Equal(DownloadFailureCause.Storage, failed.Failure);
        Assert.False(downloads.LowDisk);
        Assert.NotNull(downloads.RetryAt("first"));
    }

    [Fact]
    public async Task TheFlagPersistsAcrossARestart()
    {
        freeSpace = 10;
        await using (var downloads = Downloads())
        {
            await downloads.DownloadAsync(Request("first", FirstUrl), Token);
        }

        freeSpace = long.MaxValue;
        await using var restarted = Downloads();
        var result = await restarted.DownloadAsync(Request("second", SecondUrl), Token);

        Assert.True(restarted.LowDisk);
        Assert.Equal(DownloadFailureCause.NoDiskSpace, result.Failure);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task RetryClearsTheFlagAndTheNextNeedDownloadsAtOnce()
    {
        freeSpace = 10;
        await using (var downloads = Downloads())
        {
            await downloads.DownloadAsync(Request("first", FirstUrl), Token);
            freeSpace = long.MaxValue;

            downloads.ClearLowDisk();
            var result = await downloads.DownloadAsync(Request("first", FirstUrl), Token);

            Assert.False(downloads.LowDisk);
            Assert.True(result.Succeeded, $"{result.Failure}: {result.Detail}");
        }

        await using var restarted = Downloads();
        Assert.False(restarted.LowDisk);
    }

    [Fact]
    public async Task RetryWakesTheReferenceDataDownloadWithoutWaitingForTheInterval()
    {
        var models = new ModelFolder(Path.Combine(root, "models"), []);
        Directory.CreateDirectory(models.Root);
        File.WriteAllBytes(models.ReferenceDatabasePath, [1]);
        var state = State();
        freeSpace = 10;
        await using var downloads = Downloads();
        await downloads.DownloadAsync(Request("first", FirstUrl), Token);
        await using var referenceData = new ReferenceDataManager(
            models, new ModelInventory(state, models, TimeProvider.System), downloads, diagnostics, _ => true);

        referenceData.Start();
        await Task.Delay(200, Token);
        Assert.Empty(server.Requests);
        freeSpace = long.MaxValue;
        downloads.ClearLowDisk();

        await WaitFor(() => File.Exists(models.DetectorPath));
    }

    [Fact]
    public async Task TheSessionManagerRaisesABannerAndRetryClearsTheFlag()
    {
        var models = new ModelFolder(Path.Combine(root, "models"), []);
        var state = State();
        await using var downloads = Downloads();
        await using var referenceData = new ReferenceDataManager(
            models, new ModelInventory(state, models, TimeProvider.System), downloads, diagnostics, _ => true);
        var settings = SettingsDefaults.FirstRun("en", root, root, models.Root);
        await using var manager = new SessionManager(new SessionServices(
            () => settings,
            new FakeLogLockProbe(),
            new Dictionary<string, IEngine>(),
            referenceData,
            new ReferenceDatabase(models.ReferenceDatabasePath),
            downloads,
            () => throw new InvalidOperationException(),
            diagnostics,
            "1.0.0-test"));
        var banners = new ConcurrentQueue<Banner>();
        manager.BannerRaised += banners.Enqueue;
        freeSpace = 10;

        await downloads.DownloadAsync(Request("first", FirstUrl), Token);
        await WaitFor(() => !banners.IsEmpty);

        Assert.Equal(BannerKind.LowDisk, Assert.Single(banners).Kind);
        Assert.True(manager.LowDisk);
        manager.RetryDownloads();
        Assert.False(manager.LowDisk);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            await Task.Delay(10, Token);
        }
    }

    private StateDatabase State() => StateDatabase.Open(Path.Combine(root, "state.db"));

    private static Exception Fault(DiskFull fault) => fault switch
    {
        DiskFull.DiskFull => new IOException("disk full", unchecked((int)0x80070070)),
        DiskFull.HandleDiskFull => new IOException("disk full", unchecked((int)0x80070027)),
        _ => new SqliteException("database or disk is full", 13),
    };

    private DownloadManager Downloads() =>
        new(State(), diagnostics, TimeProvider.System, server, _ => freeSpace);

    private DownloadManager Downloads(Func<string, FileMode, FileStream> openPartial) =>
        new(State(), diagnostics, TimeProvider.System, server, _ => freeSpace) { OpenPartial = openPartial };

    private DownloadRequest Request(string item, string url) =>
        new(item, [new(new Uri(url), Path.Combine(root, item))], _ => Task.FromResult(true), 100);

    private enum DiskFull
    {
        DiskFull,
        HandleDiskFull,
        StateDatabaseFull,
    }

    private sealed class FailingStream(string path, FileMode mode, Exception fault) : FileStream(path, mode)
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(fault);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public ConcurrentQueue<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) });
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
