namespace SayWhat.Core.Models;

public enum ModelItemKind
{
    LitePair,
    Detector,
    ReferenceData,
    Slm,
}

public sealed record ModelItem(
    string Id,
    ModelItemKind Kind,
    LanguagePair? Pair,
    long SizeBytes,
    DateOnly LastUsed,
    string FileName)
{
    public const string DetectorId = "detector";

    public const string ReferenceDataId = "reference-data";

    public static string LitePairId(LanguagePair pair) => ModelFolder.RelativePathFor(pair);
}
