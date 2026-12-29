namespace SayWhat.Core.LanguageDetection;

public static class ScriptCandidates
{
    private static readonly IReadOnlySet<string> CyrillicLanguages = new HashSet<string>(StringComparer.Ordinal)
    {
        "ru", "uk", "sr", "kk", "ky", "mn", "tg", "ba", "tt", "cv", "ce", "os", "sah", "bxr",
    };

    private static readonly IReadOnlySet<string> ArabicLanguages = new HashSet<string>(StringComparer.Ordinal)
    {
        "ar", "fa", "ur", "ps", "sd", "ckb", "arz", "azb", "pnb",
    };

    private static readonly IReadOnlySet<string> DevanagariLanguages = new HashSet<string>(StringComparer.Ordinal)
    {
        "hi", "mr", "ne", "sa", "bh", "mai", "new", "gom", "dty",
    };

    public static IReadOnlySet<string>? For(TextScript script) => script switch
    {
        TextScript.Cyrillic => CyrillicLanguages,
        TextScript.Arabic => ArabicLanguages,
        TextScript.Devanagari => DevanagariLanguages,
        _ => null,
    };
}
