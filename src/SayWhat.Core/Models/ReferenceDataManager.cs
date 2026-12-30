using Microsoft.Data.Sqlite;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.ReferenceData;

namespace SayWhat.Core.Models;

public sealed class ReferenceDataManager : IAsyncDisposable
{
    private const string Component = "Model and Reference Data Manager";
    private const string StagingFolder = "fetch";
    private const string SdeTableUrl = "https://sde.evetech.net/tranquility/latest/{0}.jsonl";
    private const string DetectorUrl = "https://dl.fbaipublicfiles.com/fasttext/supervised-models/lid.176.ftz";

    // TUNE: room for the SDE tables as published (about 27 MB) and the database imported from them, with headroom.
    private const long ReferenceDataRequiredBytes = 64L * 1024 * 1024;

    private static readonly string[] Tables =
        [SdeTables.Build, SdeTables.Groups, SdeTables.Types, SdeTables.SolarSystems, SdeTables.Languages];

    private readonly ModelFolder folder;
    private readonly ModelInventory inventory;
    private readonly DownloadManager downloads;
    private readonly DiagnosticsLog diagnostics;
    private readonly Func<string, bool> detectorLoads;
    private readonly TimeProvider clock;
    private readonly SdeImportOptions importOptions;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly object placing = new();
    private Task? fetching;
    private TaskCompletionSource retried = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ReferenceDataManager(
        ModelFolder folder,
        ModelInventory inventory,
        DownloadManager downloads,
        DiagnosticsLog diagnostics,
        Func<string, bool> detectorLoads,
        TimeProvider? clock = null,
        SdeImportOptions? importOptions = null)
    {
        this.folder = folder;
        this.inventory = inventory;
        this.downloads = downloads;
        this.diagnostics = diagnostics;
        this.detectorLoads = detectorLoads;
        this.clock = clock ?? TimeProvider.System;
        this.importOptions = importOptions ?? new SdeImportOptions { Clock = this.clock };
        downloads.LowDiskChanged += OnLowDiskChanged;
    }

    public event Action<ReferenceReadiness>? ReadinessChanged;

    public event Action? ReferenceDataChanged;

    public ReferenceReadiness Readiness =>
        new([.. Enum.GetValues<ReferenceItem>().Where(item => !IsOnDisk(item))]);

    private string Staging => Path.Combine(folder.Root, StagingFolder);

    public void Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping.IsCancellationRequested, this);
            if (fetching is not null)
            {
                return;
            }

            var token = stopping.Token;
            var missing = Readiness.Missing;
            foreach (var item in missing)
            {
                diagnostics.RecordError(Component, "Missing", IdOf(item));
            }

            fetching = Task.WhenAll(missing.Select(item => Task.Run(() => KeepFetchingAsync(item, token), token)));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? unfinished;
        lock (gate)
        {
            if (stopping.IsCancellationRequested)
            {
                return;
            }

            downloads.LowDiskChanged -= OnLowDiskChanged;
            stopping.Cancel();
            unfinished = fetching;
        }

        if (unfinished is not null)
        {
            await unfinished.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        stopping.Dispose();
    }

    private static string IdOf(ReferenceItem item) =>
        item == ReferenceItem.Detector ? ModelItem.DetectorId : ModelItem.ReferenceDataId;

    private bool IsOnDisk(ReferenceItem item) =>
        File.Exists(item == ReferenceItem.Detector ? folder.DetectorPath : folder.ReferenceDatabasePath);

    private async Task KeepFetchingAsync(ReferenceItem item, CancellationToken cancellation)
    {
        while (!IsOnDisk(item))
        {
            cancellation.ThrowIfCancellationRequested();
            var retry = Volatile.Read(ref retried).Task;
            DateTimeOffset? waitUntil;
            try
            {
                waitUntil = downloads.RetryAt(IdOf(item)) ?? await FetchAsync(item, cancellation).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                diagnostics.RecordError(Component, exception.GetType().Name, IdOf(item));
                waitUntil = RetryFromNow();
            }

            if (waitUntil - clock.GetUtcNow() is { } wait && wait > TimeSpan.Zero)
            {
                await DelayOrRetryAsync(wait, retry, cancellation).ConfigureAwait(false);
            }
        }
    }

    private async Task DelayOrRetryAsync(TimeSpan wait, Task retry, CancellationToken cancellation)
    {
        try
        {
            await retry.WaitAsync(wait, clock, cancellation).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return;
        }
    }

    private void OnLowDiskChanged(bool lowDisk)
    {
        if (!lowDisk)
        {
            Interlocked.Exchange(ref retried, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    private Task<DateTimeOffset?> FetchAsync(ReferenceItem item, CancellationToken cancellation) =>
        item == ReferenceItem.Detector ? FetchDetectorAsync(cancellation) : FetchReferenceDataAsync(cancellation);

    private DateTimeOffset RetryFromNow() => clock.GetUtcNow() + DownloadManager.RetryInterval;

    private async Task<DateTimeOffset?> FetchDetectorAsync(CancellationToken cancellation)
    {
        var staged = Path.Combine(Staging, ModelFolder.DetectorFile);
        var request = new DownloadRequest(
            ModelItem.DetectorId,
            [new DownloadFile(new Uri(DetectorUrl), staged)],
            _ => Task.FromResult(detectorLoads(staged)));
        var result = await downloads.DownloadAsync(request, cancellation).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return result.RetryAt ?? RetryFromNow();
        }

        lock (placing)
        {
            File.Move(staged, folder.DetectorPath, overwrite: true);
            Record(inventory.AddDetector, ModelItem.DetectorId);
            Raise(ReadinessChanged, Readiness);
            return null;
        }
    }

    private async Task<DateTimeOffset?> FetchReferenceDataAsync(CancellationToken cancellation)
    {
        var files = Tables
            .Select(table => new DownloadFile(
                new Uri(string.Format(SdeTableUrl, table)),
                Path.Combine(Staging, table + ".jsonl")))
            .ToArray();
        var request = new DownloadRequest(
            ModelItem.ReferenceDataId,
            files,
            token => Task.FromResult(Import(token)),
            RequiredSpace: ReferenceDataRequiredBytes);
        var result = await downloads.DownloadAsync(request, cancellation).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return result.RetryAt ?? RetryFromNow();
        }

        lock (placing)
        {
            try
            {
                SdeImporter.Swap(folder.ReferenceDatabasePath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                diagnostics.RecordError(
                    Component,
                    exception.GetType().Name,
                    $"{ModelItem.ReferenceDataId}: the reference database could not be replaced; the previous one is kept");
                return RetryFromNow();
            }
            finally
            {
                DeleteTables(files);
            }

            Record(inventory.AddReferenceData, ModelItem.ReferenceDataId);
            Raise(ReferenceDataChanged);
            Raise(ReadinessChanged, Readiness);
            return null;
        }
    }

    private void Record(Func<ModelItem> add, string itemId)
    {
        try
        {
            add();
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException)
        {
            diagnostics.RecordError(Component, exception.GetType().Name, $"{itemId}: not recorded in the inventory");
        }
    }

    private void DeleteTables(IEnumerable<DownloadFile> files)
    {
        foreach (var file in files)
        {
            try
            {
                File.Delete(file.Destination);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                diagnostics.RecordError(Component, exception.GetType().Name, ModelItem.ReferenceDataId);
            }
        }
    }

    private bool Import(CancellationToken cancellation)
    {
        try
        {
            new SdeImporter(new DirectorySdeSource(Staging), importOptions)
                .Prepare(folder.ReferenceDatabasePath, cancellation);
            return true;
        }
        catch (SdeImportException exception)
        {
            diagnostics.RecordError(
                Component,
                nameof(SdeImportException),
                $"{ModelItem.ReferenceDataId}: {exception.InnerException?.GetType().Name ?? exception.Message}");
            return false;
        }
    }

    private void Raise(Action? handlers)
    {
        try
        {
            handlers?.Invoke();
        }
        catch (Exception exception)
        {
            diagnostics.RecordError(Component, exception.GetType().Name, "event handler");
        }
    }

    private void Raise<T>(Action<T>? handlers, T value) => Raise(() => handlers?.Invoke(value));
}
