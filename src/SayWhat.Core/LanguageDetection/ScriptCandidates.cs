namespace SayWhat.Core.LanguageDetection;

public static class ScriptCandidates
{
    private static readonly IReadOnlySet<string> LatinLanguages = new HashSet<string>(StringComparer.Ordinal)
    {
        "af", "als", "an", "ast", "az", "bar", "bcl", "br", "bs", "ca", "cbk", "ceb", "co", "cs", "cy", "da", "de",
        "diq", "dsb", "en", "eml", "eo", "es", "et", "eu", "fi", "fr", "frr", "fy", "ga", "gd", "gl", "gn", "gom",
        "gv", "hif", "hr", "hsb", "ht", "hu", "ia", "id", "ie", "ilo", "io", "is", "it", "jbo", "jv", "kk", "ku",
        "kw", "la", "lb", "li", "lmo", "lt", "lv", "mg", "min", "ms", "mt", "mwl", "nah", "nap", "nds", "nl", "nn",
        "no", "oc", "pam", "pfl", "pl", "pms", "pt", "qu", "rm", "ro", "sc", "scn", "sco", "sh", "sk", "sl", "so",
        "sq", "sr", "su", "sv", "sw", "tk", "tl", "tr", "tt", "ug", "uz", "vec", "vep", "vi", "vls", "vo", "wa",
        "war", "yo",
    };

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
        TextScript.Latin => LatinLanguages,
        TextScript.Cyrillic => CyrillicLanguages,
        TextScript.Arabic => ArabicLanguages,
        TextScript.Devanagari => DevanagariLanguages,
        _ => null,
    };
}
