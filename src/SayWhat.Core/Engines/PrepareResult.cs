namespace SayWhat.Core.Engines;

public abstract record PrepareResult
{
    private PrepareResult()
    {
    }

    public sealed record Ready : PrepareResult;

    /// <summary>A pending download; <see cref="Completion"/> ends as Ready, NoModel or Unavailable and never faults.</summary>
    public sealed record NeedsDownload(long SizeBytes, Task<PrepareResult>? Completion = null) : PrepareResult;

    public sealed record NoModel : PrepareResult;

    public sealed record Unavailable(string? Detail = null) : PrepareResult;
}
