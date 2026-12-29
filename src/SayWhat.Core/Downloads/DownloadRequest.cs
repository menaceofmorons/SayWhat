namespace SayWhat.Core.Downloads;

public sealed record DownloadFile(Uri Source, string Destination);

public sealed record DownloadRequest(
    string ItemId,
    IReadOnlyList<DownloadFile> Files,
    Func<CancellationToken, Task<bool>> LoadCheck,
    long? ExpectedSize = null,
    long? RequiredSpace = null);

public sealed record DownloadProgress(string ItemId, long BytesReceived, long? TotalBytes);

public enum DownloadFailureCause
{
    SourceRefused,
    NoDiskSpace,
    Network,
    Storage,
    LoadFailed,
    RetryTooSoon,
}

public sealed record DownloadResult(
    string ItemId,
    DownloadFailureCause? Failure = null,
    string? Detail = null,
    DateTimeOffset? RetryAt = null)
{
    public bool Succeeded => Failure is null;
}
