using System.Collections.Concurrent;
using System.Net;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Storage;

namespace SayWhat.Tests;

public sealed class ReferenceDataManagerTests : IAsyncDisposable
{
    private const string DetectorUrl = "https://dl.fbaipublicfiles.com/fasttext/supervised-models/lid.176.ftz";
    private const string SdeUrl = "https://sde.evetech.net/tranquility/latest/";

    private static readonly SdeImportOptions Small = new() { MinimumShipTypes = 3, MinimumSolarSystems = 3 };
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-reference-").FullName;
    private readonly ManualClock clock = new(new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeServer server = new();
    private readonly DiagnosticsLog diagnostics;
    private readonly StateDatabase state;
    private readonly ModelFolder folder;
    private readonly ModelInventory inventory;
    private readonly List<IAsyncDisposable> disposables = [];
    private readonly ConcurrentQueue<DownloadProgress> progress = new();
    private int changes;
    private bool detectorLoads = true;
    private long freeSpace = long.MaxValue;

    public ReferenceDataManagerTests()
    {
        diagnostics = new DiagnosticsLog(Path.Combine(root, "logs"), TimeSpan.FromDays(30), clock);
        state = StateDatabase.Open(Path.Combine(root, "state.db"));
        folder = new ModelFolder(Path.Combine(root, "models"), []);
        Directory.CreateDirectory(folder.Root);
        inventory = new ModelInventory(state, folder, clock);
        Publish(ships: 3);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            await disposable.DisposeAsync();
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Start_WithAnEmptyFolderFetchesBothItemsWithProgressUntilReady()
    {
        var manager = Manager();
        Assert.Equal([ReferenceItem.ReferenceData, ReferenceItem.Detector], manager.Readiness.Missing);
        var ready = WhenReady(manager);

        manager.Start();
        await ready;

        Assert.True(manager.Readiness.IsReady);
        Assert.Equal(1, changes);
        Assert.Equal("4242", new ReferenceDatabase(folder.ReferenceDatabasePath).SdeVersion);
        Assert.True(File.Exists(folder.DetectorPath));
        Assert.Contains(progress, p => p.ItemId == ModelItem.DetectorId && p.BytesReceived > 0);
        Assert.Contains(progress, p => p.ItemId == ModelItem.ReferenceDataId && p.BytesReceived > 0);
        Assert.All(progress.Where(p => p.ItemId == ModelItem.ReferenceDataId), p => Assert.Null(p.TotalBytes));
        Assert.Equal([ModelItem.DetectorId, ModelItem.ReferenceDataId], inventory.Items().Select(item => item.Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(folder.Root, "fetch")));
    }

    [Theory]
    [InlineData(ReferenceItem.Detector)]
    [InlineData(ReferenceItem.ReferenceData)]
    public async Task Start_FetchesOnlyTheMissingItemAndNamesIt(ReferenceItem missing)
    {
        if (missing == ReferenceItem.Detector)
        {
            Import(ships: 3);
        }
        else
        {
            File.WriteAllBytes(folder.DetectorPath, [1]);
        }

        var manager = Manager();
        Assert.Equal([missing], manager.Readiness.Missing);
        Assert.False(manager.Readiness.IsReady);
        var ready = WhenReady(manager);

        manager.Start();
        await ready;

        var detector = missing == ReferenceItem.Detector;
        Assert.All(server.Requests, url => Assert.Equal(detector, url == DetectorUrl));
        Assert.Contains(Entries(), entry => entry.Contains("Missing: " + (detector ? "detector" : "reference-data")));
    }

    [Fact]
    public async Task RejectedImport_LeavesTheItemMissingAndRecordsWhy()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        Publish(ships: 2);
        var manager = Manager();

        manager.Start();
        await clock.WaitForDelay(Token);

        Assert.Equal([ReferenceItem.ReferenceData], manager.Readiness.Missing);
        Assert.False(File.Exists(folder.ReferenceDatabasePath));
        Assert.False(File.Exists(folder.ReferenceDatabasePath + ".new"));
        Assert.Equal(0, changes);
        Assert.Contains(Entries(), entry => entry.Contains("Only 2 ship types"));
    }

    [Fact]
    public async Task RejectedImport_LeavesThePreviousDatabaseInUse()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        Publish(ships: 2);
        server.OnRequest = Once(() => Import(ships: 5));
        var manager = Manager();

        manager.Start();
        await clock.WaitForDelay(Token);

        Assert.Equal(5, new ReferenceDatabase(folder.ReferenceDatabasePath).ShipNames("en").Count);
    }

    [Theory]
    [InlineData(ReferenceItem.Detector)]
    [InlineData(ReferenceItem.ReferenceData)]
    public async Task FailedFetch_IsTriedAgainOnceTheIntervalHasPassedAndNotBefore(ReferenceItem item)
    {
        Block(item);
        var manager = Manager();
        var ready = WhenReady(manager);
        manager.Start();
        await clock.WaitForDelay(Token);
        var requests = server.Requests.Count;

        clock.Advance(DownloadManager.RetryInterval - TimeSpan.FromSeconds(1));

        Assert.Equal(requests, server.Requests.Count);
        Assert.False(manager.Readiness.IsReady);

        server.Blocked = null;
        clock.Advance(TimeSpan.FromSeconds(1));
        await ready;

        Assert.True(server.Requests.Count > requests);
    }

    [Fact]
    public async Task Detector_ThatDoesNotLoadIsNotPutInPlace()
    {
        Import(ships: 3);
        detectorLoads = false;
        var manager = Manager();

        manager.Start();
        await clock.WaitForDelay(Token);

        Assert.False(File.Exists(folder.DetectorPath));
        Assert.Equal([ReferenceItem.Detector], manager.Readiness.Missing);
    }

    [Fact]
    public async Task Launch_BeforeTheIntervalHasPassedWaitsForIt()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        await FailOneLaunch();
        clock.Advance(TimeSpan.FromMinutes(20));
        var requests = server.Requests.Count;
        var manager = Manager();
        var ready = WhenReady(manager);

        manager.Start();
        await clock.WaitForDelay(Token);

        Assert.Equal(requests, server.Requests.Count);
        clock.Advance(TimeSpan.FromMinutes(40));
        await ready;
    }

    [Fact]
    public async Task Launch_AfterTheIntervalHasPassedFetchesAtOnce()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        await FailOneLaunch();
        clock.Advance(DownloadManager.RetryInterval);
        var manager = Manager();
        var ready = WhenReady(manager);

        manager.Start();

        await ready;
    }

    [Fact]
    public async Task Swap_AfterSayWhatsOwnReadsReplacesTheDatabase()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        var database = new ReferenceDatabase(folder.ReferenceDatabasePath);
        server.OnRequest = Once(() =>
        {
            Import(ships: 5);
            Assert.Equal(5, database.ShipNames("en").Count);
        });
        var manager = Manager();
        var ready = WhenReady(manager);

        manager.Start();
        await ready;

        Assert.Equal(3, database.ShipNames("en").Count);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task Swap_WhileTheDatabaseIsHeldOpenKeepsTheOldOneAndRecordsTheCause()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        FileStream? held = null;
        server.OnRequest = Once(() =>
        {
            Import(ships: 5);
            held = new FileStream(folder.ReferenceDatabasePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        });
        var manager = Manager();

        manager.Start();
        await clock.WaitForDelay(Token);
        held!.Dispose();

        Assert.Equal(5, new ReferenceDatabase(folder.ReferenceDatabasePath).ShipNames("en").Count);
        Assert.False(File.Exists(folder.ReferenceDatabasePath + ".new"));
        Assert.Equal(0, changes);
        Assert.Contains(Entries(), entry => entry.Contains("could not be replaced"));
    }

    [Theory]
    [InlineData(ReferenceItem.Detector)]
    [InlineData(ReferenceItem.ReferenceData)]
    public async Task InventoryFailure_AfterTheFileIsInPlaceStillReportsItReadyAndRecordsWhy(ReferenceItem item)
    {
        if (item == ReferenceItem.Detector)
        {
            Import(ships: 3);
        }
        else
        {
            File.WriteAllBytes(folder.DetectorPath, [1]);
        }

        using (var connection = state.Connect())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE model_item";
            command.ExecuteNonQuery();
        }

        var manager = Manager();
        var ready = WhenReady(manager);

        manager.Start();
        await ready;

        Assert.Equal(item == ReferenceItem.ReferenceData ? 1 : 0, changes);
        Assert.Contains(Entries(), entry => entry.Contains("not recorded in the inventory"));
    }

    [Fact]
    public async Task ReferenceData_WithoutRoomForTheTablesAndTheImportRequestsNothing()
    {
        File.WriteAllBytes(folder.DetectorPath, [1]);
        freeSpace = 32L * 1024 * 1024;
        var manager = Manager();

        manager.Start();
        await clock.WaitForDelay(Token);

        Assert.Empty(server.Requests);
        Assert.Contains(Entries(), entry => entry.Contains("NoDiskSpace"));
    }

    private static Action Once(Action action)
    {
        var done = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
            {
                action();
            }
        };
    }

    private async Task FailOneLaunch()
    {
        Block(ReferenceItem.ReferenceData);
        var manager = Manager();
        manager.Start();
        await clock.WaitForDelay(Token);
        await manager.DisposeAsync();
        server.Blocked = null;
    }

    private void Block(ReferenceItem item)
    {
        if (item == ReferenceItem.Detector)
        {
            Import(ships: 3);
            server.Blocked = DetectorUrl;
        }
        else
        {
            File.WriteAllBytes(folder.DetectorPath, [1]);
            server.Blocked = SdeUrl;
        }
    }

    private void Publish(int ships)
    {
        var sde = SyntheticSde.Create(ships);
        foreach (var table in new[] { SdeTables.Build, SdeTables.Groups, SdeTables.Types, SdeTables.SolarSystems, SdeTables.Languages })
        {
            using var content = new MemoryStream();
            using (var stream = sde.Open(table))
            {
                stream.CopyTo(content);
            }

            server.Files[SdeUrl + table + ".jsonl"] = content.ToArray();
        }

        server.Files[DetectorUrl] = [1, 2, 3, 4];
    }

    private void Import(int ships) =>
        new SdeImporter(SyntheticSde.Create(ships), Small).Import(folder.ReferenceDatabasePath, Token);

    private ReferenceDataManager Manager()
    {
        var downloads = new DownloadManager(state, diagnostics, clock, server, _ => freeSpace);
        downloads.Progressed += progress.Enqueue;
        var manager = new ReferenceDataManager(folder, inventory, downloads, diagnostics, _ => detectorLoads, clock, Small);
        manager.ReferenceDataChanged += () => Interlocked.Increment(ref changes);
        disposables.Add(downloads);
        disposables.Add(manager);
        return manager;
    }

    private Task WhenReady(ReferenceDataManager manager)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.ReadinessChanged += readiness =>
        {
            if (readiness.IsReady)
            {
                ready.TrySetResult();
            }
        };
        return ready.Task.WaitAsync(Patience, Token);
    }

    private string[] Entries()
    {
        diagnostics.Flush();
        return File.ReadAllLines(diagnostics.FilePath);
    }

    private sealed class FakeServer : HttpMessageHandler
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = new();

        public ConcurrentQueue<string> Requests { get; } = new();

        public string? Blocked { get; set; }

        public Action? OnRequest { get; set; }

        protected override void Dispose(bool disposing)
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Enqueue(url);
            OnRequest?.Invoke();
            var found = Files.TryGetValue(url, out var content)
                && (Blocked is null || !url.StartsWith(Blocked, StringComparison.Ordinal));
            return Task.FromResult(found
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content!) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private static readonly TimeSpan ShortestRetryDelay = TimeSpan.FromMinutes(1);

        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset now = start;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override long GetTimestamp() => GetUtcNow().Ticks;

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, () => callback(state));
            timer.Change(dueTime, period);
            lock (gate)
            {
                timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (gate)
            {
                now += by;
                due = timers.Where(timer => timer.Due <= now).ToArray();
                foreach (var timer in due)
                {
                    timer.Due = null;
                }
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        public async Task WaitForDelay(CancellationToken cancellation)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            limit.CancelAfter(Patience);
            while (!HasDelay())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), limit.Token);
            }
        }

        private bool HasDelay()
        {
            lock (gate)
            {
                return timers.Any(timer => timer.Due - now >= ShortestRetryDelay);
            }
        }

        private sealed class ManualTimer(ManualClock clock, Action fire) : ITimer
        {
            public DateTimeOffset? Due { get; set; }

            public Action Fire { get; } = fire;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                }

                return true;
            }

            public void Dispose()
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
