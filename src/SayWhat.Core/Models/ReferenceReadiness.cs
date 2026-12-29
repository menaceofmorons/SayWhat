namespace SayWhat.Core.Models;

public enum ReferenceItem
{
    ReferenceData,
    Detector,
}

public sealed record ReferenceReadiness(IReadOnlyList<ReferenceItem> Missing)
{
    public bool IsReady => Missing.Count == 0;
}
