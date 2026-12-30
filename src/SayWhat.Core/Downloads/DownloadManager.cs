using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Data.Sqlite;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Storage;

namespace SayWhat.Core.Downloads;

public sealed class DownloadManager : IAsyncDisposable
{
    public const string PartialSuffix = ".partial";

    public const string UncheckedSuffix = ".unchecked";

    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan IdleReadTimeout = TimeSpan.FromSeconds(60);

    private const string Component = "Download Manager";
    private const string LowDiskFlag = "low-disk";
    private const int LoadAttempts = 2;
    private const int MaximumRedirects = 10;
    private const int BufferSize = 81920;
    private const int DiskFullResult = unchecked((int)0x80070070);
    private const int HandleDiskFullResult = unchecked((int)0x80070027);
    private const int SqliteFullCode = 13;

    private readonly DownloadStateStore states;
    private readonly AppFlagStore flags;
    private readonly object flagging = new();
    private volatile bool lowDisk;
    private readonly DiagnosticsLog diagnostics;
    private readonly TimeProvider clock;
    private readonly HttpClient client;
    private readonly Func<string, long?> freeSpace;
    private readonly TimeSpan idleReadTimeout;
    private readonly CancellationTokenSource stopping = new();
    private readonly Dictionary<string, Task<DownloadResult>> running = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private double? bytesPerSecond;

    public DownloadManager(StateDatabase state, DiagnosticsLog diagnostics, TimeProvider? clock = null)
        : this(
            state,
            diagnostics,
            clock ?? TimeProvider.System,
            new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false },
            AvailableSpace)
    {
    }

    internal DownloadManager(
        StateDatabase state,
        DiagnosticsLog diagnostics,
        TimeProvider clock,
        HttpMessageHandler handler,
        Func<string, long?> freeSpace,
        TimeSpan? idleReadTimeout = null)
    {
        states = new DownloadStateStore(state);
        flags = new AppFlagStore(state);
        lowDisk = flags.IsSet(LowDiskFlag);
        this.diagnostics = diagnostics;
        this.clock = clock;
        client = new HttpClient(handler);
        this.freeSpace = freeSpace;
        this.idleReadTimeout = idleReadTimeout ?? IdleReadTimeout;
    }

    internal Func<string, FileMode, FileStream> OpenPartial { get; init; } =
        (path, mode) => new FileStream(path, mode);

    public event Action<DownloadProgress>? Progressed;

    public event Action<DownloadResult>? Completed;

    public event Action<DownloadResult>? Failed;

    public event Action<bool>? LowDiskChanged;

    public bool LowDisk => lowDisk;

    public double? BytesPerSecond
    {
        get
        {
            lock (gate)
            {
                return bytesPerSecond;
            }
        }
    }

    public TimeSpan? EstimateDuration(long sizeBytes) =>
        BytesPerSecond is { } speed ? TimeSpan.FromSeconds(sizeBytes / speed) : null;

    public DateTimeOffset? RetryAt(string itemId)
    {
        var now = clock.GetUtcNow();
        if (lowDisk)
        {
            return now + RetryInterval;
        }

        return states.LastFailure(itemId) is { } failed && failed + RetryInterval > now
            ? failed + RetryInterval
            : null;
    }

    public void ClearLowDisk() => SetLowDisk(false);

    public Task<DownloadResult> DownloadAsync(DownloadRequest request, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ItemId);
        ArgumentOutOfRangeException.ThrowIfZero(request.Files.Count);

        Task<DownloadResult>? download;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping.IsCancellationRequested, this);
            if (!running.TryGetValue(request.ItemId, out download))
            {
                var token = stopping.Token;
                download = Task.Run(() => RunAsync(request, token), token);
                running[request.ItemId] = download;
            }
        }

        return download.WaitAsync(cancellation);
    }

    public async ValueTask DisposeAsync()
    {
        Task[] unfinished;
        lock (gate)
        {
            if (stopping.IsCancellationRequested)
            {
                return;
            }

            stopping.Cancel();
            unfinished = [.. running.Values];
        }

        await Task.WhenAll(unfinished).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        client.Dispose();
        stopping.Dispose();
    }

    private static long? AvailableSpace(string path)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long LengthOf(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static string? ValidatorOf(HttpResponseMessage response) =>
        response.Headers.ETag is { IsWeak: false } tag
            ? tag.Tag
            : response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture);

    private static RangeConditionHeaderValue ConditionFor(string validator) =>
        validator.StartsWith('"')
            ? new RangeConditionHeaderValue(new EntityTagHeaderValue(validator))
            : new RangeConditionHeaderValue(DateTimeOffset.Parse(validator, CultureInfo.InvariantCulture));

    private static bool ContinuesSaved(HttpResponseMessage response, SavedDownload saved, long offset)
    {
        var range = response.Content.Headers.ContentRange;
        return range?.From == offset
            && (ValidatorOf(response) ?? saved.Validator) == saved.Validator
            && (saved.TotalSize is null || range.Length is null || range.Length == saved.TotalSize);
    }

    private static bool HoldsAll(HttpResponseMessage response, SavedDownload saved, long offset) =>
        offset == saved.TotalSize
        && response.Content.Headers.ContentRange?.Length == offset
        && (ValidatorOf(response) ?? saved.Validator) == saved.Validator;

    private static void ReturnUnchecked(DownloadRequest request)
    {
        foreach (var file in request.Files)
        {
            var marker = file.Destination + UncheckedSuffix;
            if (!File.Exists(marker))
            {
                continue;
            }

            var partial = file.Destination + PartialSuffix;
            if (File.Exists(partial))
            {
                File.Delete(file.Destination);
            }
            else if (File.Exists(file.Destination))
            {
                File.Move(file.Destination, partial);
            }

            File.Delete(marker);
        }
    }

    private async Task<DownloadResult> RunAsync(DownloadRequest request, CancellationToken cancellation)
    {
        DownloadResult result;
        try
        {
            result = await AttemptAsync(request, cancellation).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                running.Remove(request.ItemId);
            }
        }

        Raise(result.Succeeded ? Completed : Failed, result);
        return result;
    }

    private async Task<DownloadResult> AttemptAsync(DownloadRequest request, CancellationToken cancellation)
    {
        try
        {
            if (lowDisk)
            {
                return new DownloadResult(request.ItemId, DownloadFailureCause.NoDiskSpace, "low-disk flag set");
            }

            if (RetryAt(request.ItemId) is { } retryAt)
            {
                return new DownloadResult(request.ItemId, DownloadFailureCause.RetryTooSoon, RetryAt: retryAt);
            }

            await FetchUntilLoadedAsync(request, cancellation).ConfigureAwait(false);
            return new DownloadResult(request.ItemId);
        }
        catch (DownloadException exception)
        {
            return Fail(request, exception.Cause, exception.Message);
        }
        catch (Exception exception) when (IsDiskFull(exception))
        {
            var free = freeSpace(request.Files[0].Destination)?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            return Fail(request, DownloadFailureCause.NoDiskSpace, $"disk full, free {free}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            return Fail(request, DownloadFailureCause.Storage, exception.GetType().Name);
        }
    }

    private static bool IsDiskFull(Exception exception) =>
        exception is IOException { HResult: DiskFullResult or HandleDiskFullResult }
            or SqliteException { SqliteErrorCode: SqliteFullCode };

    private DownloadResult Fail(DownloadRequest request, DownloadFailureCause cause, string detail)
    {
        var now = clock.GetUtcNow();
        diagnostics.RecordError(Component, cause.ToString(), $"{request.ItemId}: {detail}");
        if (cause == DownloadFailureCause.NoDiskSpace)
        {
            SetLowDisk(true);
            return new DownloadResult(request.ItemId, cause, detail);
        }

        try
        {
            states.RecordFailure(request.ItemId, request.Files.Select(file => file.Source), now);
        }
        catch (SqliteException exception)
        {
            diagnostics.RecordError(Component, exception.GetType().Name, request.ItemId);
        }

        return new DownloadResult(request.ItemId, cause, detail, now + RetryInterval);
    }

    private void SetLowDisk(bool value)
    {
        lock (flagging)
        {
            if (lowDisk == value)
            {
                return;
            }

            lowDisk = value;
            try
            {
                if (value)
                {
                    flags.Set(LowDiskFlag, clock.GetUtcNow());
                }
                else
                {
                    flags.Clear(LowDiskFlag);
                }
            }
            catch (SqliteException exception)
            {
                diagnostics.RecordError(Component, exception.GetType().Name, LowDiskFlag);
            }
        }

        Raise(LowDiskChanged, value);
    }

    private async Task FetchUntilLoadedAsync(DownloadRequest request, CancellationToken cancellation)
    {
        var refused = request.Files.FirstOrDefault(file => !DownloadSources.IsAllowed(file.Source));
        if (refused is not null)
        {
            throw Refused(refused.Source);
        }

        states.KeepOnly(request.ItemId, request.Files.Select(file => file.Source));
        ReturnUnchecked(request);
        for (var attempt = 0; attempt < LoadAttempts; attempt++)
        {
            await FetchAsync(request, cancellation).ConfigureAwait(false);
            foreach (var file in request.Files)
            {
                File.Create(file.Destination + UncheckedSuffix).Dispose();
                File.Move(file.Destination + PartialSuffix, file.Destination, overwrite: true);
            }

            var loaded = await LoadsAsync(request, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (!loaded)
            {
                foreach (var file in request.Files)
                {
                    File.Delete(file.Destination);
                }
            }

            foreach (var file in request.Files)
            {
                File.Delete(file.Destination + UncheckedSuffix);
            }

            states.Clear(request.ItemId);
            if (loaded)
            {
                return;
            }
        }

        throw new DownloadException(DownloadFailureCause.LoadFailed, "the downloaded files did not load twice");
    }

    private async Task<bool> LoadsAsync(DownloadRequest request, CancellationToken cancellation)
    {
        try
        {
            return await request.LoadCheck(cancellation).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellation.IsCancellationRequested)
        {
            diagnostics.RecordError(Component, exception.GetType().Name, $"{request.ItemId}: load check");
            return false;
        }
    }

    private async Task FetchAsync(DownloadRequest request, CancellationToken cancellation)
    {
        foreach (var file in request.Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file.Destination))!);
        }

        var transfer = new Transfer(request);
        if ((request.RequiredSpace ?? request.ExpectedSize) is { } required)
        {
            var held = request.Files.Sum(file => LengthOf(file.Destination + PartialSuffix));
            RequireSpace(request.Files[0].Destination, required - held);
        }

        foreach (var file in request.Files)
        {
            await FetchFileAsync(transfer, file, cancellation).ConfigureAwait(false);
        }
    }

    private async Task FetchFileAsync(Transfer transfer, DownloadFile file, CancellationToken cancellation)
    {
        var itemId = transfer.Request.ItemId;
        var partial = file.Destination + PartialSuffix;
        var saved = states.Find(itemId, file.Source);
        var offset = saved?.Validator is null ? 0 : LengthOf(partial);
        while (true)
        {
            using var response = await SendAsync(file.Source, offset, saved?.Validator, cancellation).ConfigureAwait(false);
            if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                if (HoldsAll(response, saved!, offset))
                {
                    Report(transfer, offset, offset);
                    transfer.Finished += offset;
                    return;
                }

                offset = Discard(partial);
                continue;
            }

            if (offset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (!ContinuesSaved(response, saved!, offset))
                {
                    offset = Discard(partial);
                    continue;
                }
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                offset = 0;
            }
            else
            {
                throw new DownloadException(
                    DownloadFailureCause.Network,
                    $"{file.Source.IdnHost} answered {(int)response.StatusCode}");
            }

            var length = response.Content.Headers.ContentLength;
            var total = offset == 0 ? length : response.Content.Headers.ContentRange?.Length ?? saved!.TotalSize;
            var validator = offset == 0 ? ValidatorOf(response) : saved!.Validator;
            if (offset == 0)
            {
                Discard(partial);
            }

            if (length is { } remaining)
            {
                RequireSpace(partial, remaining);
            }

            states.Save(itemId, file.Source, offset, total, validator);
            await CopyAsync(transfer, file, response, offset, total, cancellation).ConfigureAwait(false);
            return;
        }
    }

    private static long Discard(string partial)
    {
        File.Delete(partial);
        return 0;
    }

    private async Task<HttpResponseMessage> SendAsync(
        Uri source,
        long offset,
        string? validator,
        CancellationToken cancellation)
    {
        var target = source;
        for (var redirects = 0; redirects <= MaximumRedirects; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                request.Headers.IfRange = ConditionFor(validator!);
            }

            HttpResponseMessage response;
            try
            {
                response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (IsNetworkFault(exception, cancellation))
            {
                throw new DownloadException(DownloadFailureCause.Network, $"{target.IdnHost}: {exception.GetType().Name}");
            }

            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                || response.Headers.Location is not { } location)
            {
                return response;
            }

            response.Dispose();
            target = new Uri(target, location);
            if (!DownloadSources.IsAllowed(target))
            {
                throw Refused(target);
            }
        }

        throw new DownloadException(DownloadFailureCause.Network, $"{source.IdnHost}: too many redirects");
    }

    private async Task CopyAsync(
        Transfer transfer,
        DownloadFile file,
        HttpResponseMessage response,
        long offset,
        long? total,
        CancellationToken cancellation)
    {
        var host = file.Source.IdnHost;
        var partial = file.Destination + PartialSuffix;
        var received = offset;
        var started = clock.GetTimestamp();
        try
        {
            await using var target = OpenPartial(partial, offset == 0 ? FileMode.Create : FileMode.Append);
            await using var body = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            Report(transfer, received, total);
            while (true)
            {
                int count;
                try
                {
                    count = await ReadAsync(body, buffer, cancellation).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsNetworkFault(exception, cancellation))
                {
                    throw new DownloadException(DownloadFailureCause.Network, $"{host}: {exception.GetType().Name}");
                }

                if (count == 0)
                {
                    break;
                }

                await target.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                received += count;
                Report(transfer, received, total);
            }

            target.Flush(flushToDisk: true);
        }
        finally
        {
            transfer.Bytes += received - offset;
            transfer.Elapsed += clock.GetElapsedTime(started);
            Measure(transfer);
            states.SaveReceived(transfer.Request.ItemId, file.Source, received);
        }

        if (total is { } size && received != size)
        {
            if (received > size)
            {
                Discard(partial);
            }

            throw new DownloadException(DownloadFailureCause.Network, $"{host}: ended after {received} of {size} bytes");
        }

        transfer.Finished += received;
    }

    private async Task<int> ReadAsync(Stream body, Memory<byte> buffer, CancellationToken cancellation)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        idle.CancelAfter(idleReadTimeout);
        return await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
    }

    private static bool IsNetworkFault(Exception exception, CancellationToken cancellation) =>
        exception is HttpRequestException or IOException
        || (exception is OperationCanceledException && !cancellation.IsCancellationRequested);

    private static DownloadException Refused(Uri source) =>
        new(DownloadFailureCause.SourceRefused, $"{source.Scheme} source {source.Host} is not allowed");

    private void RequireSpace(string path, long required)
    {
        if (freeSpace(path) is { } free && required > free)
        {
            throw new DownloadException(DownloadFailureCause.NoDiskSpace, $"needs {required} bytes, free {free}");
        }
    }

    private void Measure(Transfer transfer)
    {
        if (transfer.Bytes > 0 && transfer.Elapsed > TimeSpan.Zero)
        {
            lock (gate)
            {
                bytesPerSecond = transfer.Bytes / transfer.Elapsed.TotalSeconds;
            }
        }
    }

    private void Report(Transfer transfer, long fileReceived, long? fileTotal)
    {
        var request = transfer.Request;
        var total = request.ExpectedSize ?? (request.Files.Count == 1 ? fileTotal : null);
        Raise(Progressed, new DownloadProgress(request.ItemId, transfer.Finished + fileReceived, total));
    }

    private void Raise<T>(Action<T>? handlers, T value)
    {
        try
        {
            handlers?.Invoke(value);
        }
        catch (Exception exception)
        {
            diagnostics.RecordError(Component, exception.GetType().Name, "event handler");
        }
    }

    private sealed class Transfer(DownloadRequest request)
    {
        public DownloadRequest Request { get; } = request;

        public long Finished { get; set; }

        public long Bytes { get; set; }

        public TimeSpan Elapsed { get; set; }
    }

    private sealed class DownloadException(DownloadFailureCause cause, string message) : Exception(message)
    {
        public DownloadFailureCause Cause { get; } = cause;
    }
}
