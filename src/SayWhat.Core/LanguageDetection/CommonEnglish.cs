using System.Text.RegularExpressions;

namespace SayWhat.Core.LanguageDetection;

public static class CommonEnglish
{
    public const string LanguageCode = "en";

    private const string ListResource = "SayWhat.Core.LanguageDetection.CommonEnglishWords.txt";

    private static readonly Regex Markup = new(
        @"</?(?:b|i|u|br)\s*/?>|</?(?:color|font)\b[^<>]*>",
        RegexOptions.CultureInvariant);

    private static readonly Regex Word = new(
        @"\p{L}[\p{L}\p{M}]*(?:'\p{L}[\p{L}\p{M}]*)*",
        RegexOptions.CultureInvariant);

    public static IReadOnlySet<string> Words { get; } = LoadWords();

    public static IReadOnlySet<string> Contractions { get; } = BuildContractions();

    public static bool IsWholeLine(string text)
    {
        var words = WordsOf(text);
        return words.Count > 0 && words.All(IsCommon);
    }

    public static IReadOnlyList<string> WordsOf(string text)
    {
        var plain = Markup.Replace(text.ToLowerInvariant().Replace('’', '\''), " ");
        plain = SetAside.Url.Replace(plain, " ");
        return Word.Matches(plain).Select(match => match.Value).ToList();
    }

    private static bool IsCommon(string word) =>
        Words.Contains(word) || (word.Contains('\'') && Contractions.Contains(word.Replace("'", string.Empty)));

    private static HashSet<string> LoadWords()
    {
        using var stream = typeof(CommonEnglish).Assembly.GetManifestResourceStream(ListResource)
            ?? throw new InvalidOperationException(ListResource + " is not embedded");
        using var reader = new StreamReader(stream);
        var words = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } word)
        {
            words.Add(word);
        }

        return words;
    }

    private static HashSet<string> BuildContractions()
    {
        var subjects = "i you he she it we they that there what who how where".Split(' ');
        var endings = "m re s ll ve d".Split(' ');
        var auxiliaries = "do does did ca wo is are was were has have had could would should".Split(' ');
        return subjects
            .SelectMany(subject => endings.Select(ending => subject + ending))
            .Concat(auxiliaries.Select(auxiliary => auxiliary + "nt"))
            .ToHashSet(StringComparer.Ordinal);
    }
}
