using System.Globalization;
using SayWhat.Core.LanguageDetection;

namespace SayWhat.Tests;

public class CommonEnglishListTests
{
    private const string SourceVariable = "SAYWHAT_FREQUENCY_LISTS";
    private const string OutputVariable = "SAYWHAT_COMMON_WORDS_OUTPUT";
    private const int CandidateCount = 15_000;
    private const int AlwaysKeptCount = 500;
    private const double ForeignShareLimit = 10;
    private const int KeptCount = 14_568;

    private static readonly string[] ForeignLanguages = ["de", "fr", "es", "it", "pt", "nl", "sv", "pl"];

    public static bool SourceListsAvailable => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SourceVariable));

    private static string ShippedList => Path.Combine(RepoPaths.SrcDirectory, "SayWhat.Core", "LanguageDetection", "CommonEnglishWords.txt");

    [Fact]
    public void ShippedList_HasTheExpectedNumberOfDistinctWords()
    {
        var lines = File.ReadAllLines(ShippedList);

        Assert.Equal(KeptCount, lines.Length);
        Assert.Equal(KeptCount, CommonEnglish.Words.Count);
        Assert.All(lines, line => Assert.False(string.IsNullOrWhiteSpace(line)));
    }

    [Fact]
    public void Notice_ShipsBesideTheAssemblyWithSourceLicenceAndChange()
    {
        var notice = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "CommonEnglishWords.NOTICE.txt"));

        Assert.Contains("https://github.com/hermitdave/FrequencyWords", notice);
        Assert.Contains("https://creativecommons.org/licenses/by-sa/4.0/", notice);
        Assert.Contains("Changes made by SayWhat", notice);
    }

    [Fact(Skip = "set SAYWHAT_FREQUENCY_LISTS to the folder holding the {language}_50k.txt lists", SkipUnless = nameof(SourceListsAvailable), SkipType = typeof(CommonEnglishListTests))]
    public void ShippedList_IsWhatTheSourceListsGenerate()
    {
        var folder = Environment.GetEnvironmentVariable(SourceVariable)!;
        var english = Load(folder, CommonEnglish.LanguageCode);
        var foreign = ForeignLanguages.Select(language => Load(folder, language).Shares).ToList();

        var candidates = english.Ranked.Take(CandidateCount).ToList();
        var kept = candidates
            .Where((word, index) => index < AlwaysKeptCount
                || CommonEnglish.Contractions.Contains(word)
                || foreign.Max(shares => shares.GetValueOrDefault(word)) / english.Shares[word] <= ForeignShareLimit)
            .ToList();

        var output = Environment.GetEnvironmentVariable(OutputVariable);
        if (!string.IsNullOrWhiteSpace(output))
        {
            File.WriteAllText(output, string.Concat(kept.Select(word => word + "\n")));
        }

        Assert.Equal(KeptCount, kept.Count);
        Assert.Equal(CandidateCount - KeptCount, candidates.Count - kept.Count);
        Assert.Equal(kept, File.ReadAllLines(ShippedList));
    }

    private static (List<string> Ranked, Dictionary<string, double> Shares) Load(string folder, string language)
    {
        var ranked = new List<string>();
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in File.ReadLines(Path.Combine(folder, language + "_50k.txt")))
        {
            var separator = row.LastIndexOf(' ');
            var word = row[..separator];
            if (counts.TryAdd(word, long.Parse(row[(separator + 1)..], CultureInfo.InvariantCulture)))
            {
                ranked.Add(word);
            }
        }

        var total = (double)counts.Values.Sum();
        return (ranked, counts.ToDictionary(pair => pair.Key, pair => pair.Value / total, StringComparer.Ordinal));
    }
}
