namespace SayWhat.Core.LanguageDetection;

public static class ShortLatinLines
{
    public const int LengthLimit = 25;

    public const double OtherLanguageFloor = 0.6;

    // TUNE: how common each language is in EVE chat, so short English lines are not taken for another language.
    public const double EnglishWeight = 3;

    public const double CommonLanguageWeight = 2;

    public const double OtherLanguageWeight = 1;

    public static bool Includes(string text) => text.Length < LengthLimit;

    public static double WeightOf(string languageCode) => languageCode switch
    {
        "en" => EnglishWeight,
        "de" or "fr" or "es" => CommonLanguageWeight,
        _ => OtherLanguageWeight,
    };

    public static (string LanguageCode, double Share)? Rank(IEnumerable<(string LanguageCode, double Score)> candidates)
    {
        var weighted = candidates
            .Select(candidate => (candidate.LanguageCode, Score: candidate.Score * WeightOf(candidate.LanguageCode)))
            .ToList();
        var total = weighted.Sum(candidate => candidate.Score);
        if (total <= 0)
        {
            return null;
        }

        var top = weighted.MaxBy(candidate => candidate.Score);
        return (top.LanguageCode, top.Score / total);
    }
}
