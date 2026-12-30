namespace SayWhat.Core.Engines;

public abstract record PrepareResult
{
    private PrepareResult()
    {
    }

    public sealed record Ready : PrepareResult;

    public sealed record NeedsDownload(long SizeBytes, Task<PrepareResult>? Completion = null) : PrepareResult;

    public sealed record NoModel : PrepareResult;

    public sealed record Unavailable(string? Detail = null) : PrepareResult;
}
