using System.Text;

namespace SayWhat.Core.LanguageDetection;

public enum DetectionOutcomeKind
{
    NotRun,
    Unknown,
    SameLanguage,
    Detected,
}

public sealed record DetectionOutcome(DetectionOutcomeKind Kind, string? LanguageCode, double Confidence)
{
    public static DetectionOutcome NotRun { get; } = new(DetectionOutcomeKind.NotRun, null, 0);

    public static DetectionOutcome Unknown { get; } = new(DetectionOutcomeKind.Unknown, null, 0);
}

public static class DetectionRunner
{
    public const double DefaultConfidenceCutoff = 0.5;

    public static DetectionOutcome Run(
        string? text,
        string targetLanguage,
        ILanguageDetector detector,
        bool translationEnabled,
        IEnumerable<string>? shipNames = null,
        double confidenceCutoff = DefaultConfidenceCutoff) =>
        Run(text, targetLanguage, detector, translationEnabled, new ShipNameMatcher(shipNames), confidenceCutoff);

    public static DetectionOutcome Run(
        string? text,
        string targetLanguage,
        ILanguageDetector detector,
        bool translationEnabled,
        ShipNameMatcher shipNameMatcher,
        double confidenceCutoff = DefaultConfidenceCutoff)
    {
        if (!translationEnabled)
        {
            return DetectionOutcome.NotRun;
        }

        var setAside = SetAside.Apply(text, shipNameMatcher);
        if (setAside.HasNoLetters)
        {
            return DetectionOutcome.Unknown;
        }

        var script = ScriptCheck.Check(setAside.Text);
        return script.Kind switch
        {
            ScriptCheckKind.Decided => Classify(script.LanguageCode, 1, targetLanguage),
            ScriptCheckKind.Latin or ScriptCheckKind.SharedScript =>
                Statistical(setAside.Text, script, targetLanguage, detector, confidenceCutoff),
            _ => DetectionOutcome.Unknown,
        };
    }

    private static DetectionOutcome Statistical(
        string text,
        ScriptCheckResult script,
        string targetLanguage,
        ILanguageDetector detector,
        double confidenceCutoff)
    {
        if (!detector.IsReady)
        {
            return DetectionOutcome.Unknown;
        }

        if (CommonEnglish.IsWholeLine(text))
        {
            return Classify(CommonEnglish.LanguageCode, 1, targetLanguage);
        }

        var isLatin = script.Kind == ScriptCheckKind.Latin;
        var result = detector.Detect(isLatin ? LowerCaseIfAllCapitals(text) : text);
        if (result.IsUnknown || result.Confidence < confidenceCutoff)
        {
            return DetectionOutcome.Unknown;
        }

        var candidates = script.Kind == ScriptCheckKind.SharedScript ? ScriptCandidates.For(script.DominantScript) : null;
        if (candidates is not null && !candidates.Contains(result.LanguageCode!))
        {
            return DetectionOutcome.Unknown;
        }

        var outcome = Classify(result.LanguageCode, result.Confidence, targetLanguage);
        var isWeakShortGuess = isLatin
            && outcome.Kind == DetectionOutcomeKind.Detected
            && ShortLatinLines.Includes(text)
            && (result.Confidence < ShortLatinLines.OtherLanguageFloor
                || (result.LanguageCode != "en" && result.RawScore < ShortLatinLines.OtherLanguageRawFloor));
        return isWeakShortGuess ? DetectionOutcome.Unknown : outcome;
    }

    private static string LowerCaseIfAllCapitals(string text) =>
        text.EnumerateRunes().Where(Rune.IsLetter).All(Rune.IsUpper) ? text.ToLowerInvariant() : text;

    private static DetectionOutcome Classify(string? languageCode, double confidence, string targetLanguage)
    {
        if (languageCode is null)
        {
            return DetectionOutcome.Unknown;
        }

        var kind = string.Equals(languageCode, targetLanguage, StringComparison.OrdinalIgnoreCase)
            ? DetectionOutcomeKind.SameLanguage
            : DetectionOutcomeKind.Detected;
        return new DetectionOutcome(kind, languageCode, confidence);
    }
}
