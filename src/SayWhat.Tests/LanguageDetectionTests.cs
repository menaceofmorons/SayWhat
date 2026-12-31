using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Settings;
using SayWhat.Platform.Windows;

namespace SayWhat.Tests;

public class LanguageDetectionTests
{
    private sealed class StandInDetector(string? language, double confidence, bool ready = true, double? rawScore = null) : ILanguageDetector
    {
        public int Calls { get; private set; }

        public string? LastText { get; private set; }

        public bool IsReady => ready;

        public DetectionResult Detect(string text)
        {
            Calls++;
            LastText = text;
            return new DetectionResult(language, confidence, TextScript.Latin) { RawScore = rawScore ?? confidence };
        }
    }

    private static DetectionOutcome Run(string text, StandInDetector detector, string target = "en", bool translation = true, string[]? ships = null) =>
        DetectionRunner.Run(text, target, detector, translation, ships);

    [Fact]
    public void BelowTheCutoff_IsUnknown()
    {
        var outcome = Run("hello there friend", new StandInDetector("de", 0.49));

        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }

    [Fact]
    public void AtTheCutoff_CarriesTheLanguage()
    {
        var outcome = Run("hello there my old friend", new StandInDetector("de", DetectionRunner.DefaultConfidenceCutoff));

        Assert.Equal(new DetectionOutcome(DetectionOutcomeKind.Detected, "de", 0.5), outcome);
    }

    [Theory]
    [InlineData("hallo mein freund", "de", 0.59, 0.5, DetectionOutcomeKind.Unknown)]
    [InlineData("hallo mein freund", "de", 0.60, 0.5, DetectionOutcomeKind.Detected)]
    [InlineData("hallo mein alter freund!", "de", 0.59, 0.5, DetectionOutcomeKind.Unknown)]
    [InlineData("hallo mein alter freund!!", "de", 0.5, 0.5, DetectionOutcomeKind.Detected)]
    [InlineData("hallo mein freund 1234567890", "de", 0.59, 0.5, DetectionOutcomeKind.Unknown)]
    [InlineData("hallo mein freund", "de", 0.65, 0.7, DetectionOutcomeKind.Unknown)]
    [InlineData("hello there friend", "en", 0.5, 0.5, DetectionOutcomeKind.SameLanguage)]
    [InlineData("hello there friend", "en", 0.49, 0.5, DetectionOutcomeKind.Unknown)]
    [InlineData("привет друг", "ru", 0.5, 0.5, DetectionOutcomeKind.Detected)]
    public void ShortLatinLine_NeedsMoreConfidenceForAnotherLanguage(string text, string language, double confidence, double cutoff, DetectionOutcomeKind expected)
    {
        var outcome = DetectionRunner.Run(text, "en", new StandInDetector(language, confidence), true, confidenceCutoff: cutoff);

        Assert.Equal(expected, outcome.Kind);
    }

    [Theory]
    [InlineData("hallo mein freund", "fr", "en", 0.49, DetectionOutcomeKind.Unknown)]
    [InlineData("hallo mein freund", "fr", "en", 0.50, DetectionOutcomeKind.Detected)]
    [InlineData("hallo mein alter freund!", "fr", "en", 0.49, DetectionOutcomeKind.Unknown)]
    [InlineData("hallo mein alter freund!!", "fr", "en", 0.49, DetectionOutcomeKind.Detected)]
    [InlineData("hello there friend", "en", "de", 0.49, DetectionOutcomeKind.Detected)]
    [InlineData("hello there friend", "en", "en", 0.49, DetectionOutcomeKind.SameLanguage)]
    [InlineData("hallo mein freund", "de", "de", 0.49, DetectionOutcomeKind.SameLanguage)]
    public void ShortLatinGuess_OtherThanEnglishOrTheTarget_AlsoNeedsTheRawScore(string text, string language, string target, double rawScore, DetectionOutcomeKind expected)
    {
        var outcome = DetectionRunner.Run(text, target, new StandInDetector(language, 0.89, rawScore: rawScore), true);

        Assert.Equal(expected, outcome.Kind);
    }

    [Theory]
    [InlineData("WHERE ARE YOU", "where are you")]
    [InlineData("¿DÓNDE ESTÁS?", "¿dónde estás?")]
    [InlineData("Where ARE YOU", "Where ARE YOU")]
    [InlineData("ГДЕ ТЫ", "ГДЕ ТЫ")]
    public void OnlyALatinLineAllInCapitals_ReachesTheDetectorInLowerCase(string text, string detected)
    {
        var detector = new StandInDetector("en", 0.9);

        Run(text, detector);

        Assert.Equal(detected, detector.LastText);
    }

    [Theory]
    [InlineData("sr", true)]
    [InlineData("en", true)]
    [InlineData("th", false)]
    [InlineData("ja", false)]
    [InlineData("mk", false)]
    public void LatinCandidates_AreOnlyLanguagesWrittenInLatin(string language, bool candidate)
    {
        Assert.Equal(candidate, ScriptCandidates.For(TextScript.Latin)!.Contains(language));
    }

    [Theory]
    [InlineData("en", 3)]
    [InlineData("de", 2)]
    [InlineData("fr", 2)]
    [InlineData("es", 2)]
    [InlineData("hu", 1)]
    [InlineData("it", 1)]
    public void ShortLatinLines_WeighLanguagesByHowCommonTheyAre(string language, double weight)
    {
        Assert.Equal(weight, ShortLatinLines.WeightOf(language));
    }

    [Fact]
    public void ShortLatinLines_RankTheWeightedScoresAsSharesOfTheirTotal()
    {
        var best = ShortLatinLines.Rank([("hu", 0.5), ("en", 0.3), ("de", 0.1)]);

        Assert.NotNull(best);
        Assert.Equal("en", best.Value.LanguageCode);
        Assert.Equal(0.9 / 1.6, best.Value.Share, 6);
        Assert.Equal(0.3, best.Value.RawScore, 6);
    }

    [Fact]
    public void ShortLatinLines_WithNoCandidateLeft_RankNothing()
    {
        Assert.Null(ShortLatinLines.Rank([]));
    }

    [Theory]
    [InlineData(24, true)]
    [InlineData(25, false)]
    public void ShortLatinLines_AreThoseUnderTwentyFiveCharacters(int length, bool included)
    {
        Assert.Equal(included, ShortLatinLines.Includes(new string('a', length)));
    }

    [Fact]
    public void TargetLanguage_IsSameLanguagePassThrough()
    {
        var outcome = Run("hello there friend", new StandInDetector("en", 0.9));

        Assert.Equal(DetectionOutcomeKind.SameLanguage, outcome.Kind);
    }

    [Fact]
    public void OtherLanguage_IsDetected()
    {
        var outcome = Run("hallo mein freund", new StandInDetector("de", 0.9));

        Assert.Equal(DetectionOutcomeKind.Detected, outcome.Kind);
        Assert.Equal("de", outcome.LanguageCode);
    }

    [Fact]
    public void SharedScript_AcceptsACandidateAndRejectsAForeignLanguage()
    {
        var accepted = Run("привет друг", new StandInDetector("ru", 0.9));
        var rejected = Run("привет друг", new StandInDetector("en", 0.9));

        Assert.Equal("ru", accepted.LanguageCode);
        Assert.Equal(DetectionOutcomeKind.Unknown, rejected.Kind);
    }

    [Theory]
    [InlineData(TextScript.Cyrillic, "ru uk sr kk ky mn tg ba tt cv ce os sah bxr")]
    [InlineData(TextScript.Devanagari, "hi mr ne sa bh mai new gom dty")]
    public void SharedScript_CandidatesAreExactlyTheDesignList(TextScript script, string languages)
    {
        Assert.Equal(
            languages.Split(' ').Order(StringComparer.Ordinal),
            ScriptCandidates.For(script)!.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("привет друг", "be")]
    [InlineData("привет друг", "bg")]
    [InlineData("привет друг", "mk")]
    [InlineData("नमस्ते दोस्त", "en")]
    public void SharedScript_ResultOutsideTheCandidateSet_IsUnknown(string text, string language)
    {
        var outcome = Run(text, new StandInDetector(language, 0.99));

        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }

    [Fact]
    public void Devanagari_AcceptsACandidate()
    {
        var outcome = Run("नमस्ते दोस्त", new StandInDetector("hi", 0.9));

        Assert.Equal(DetectionOutcomeKind.Detected, outcome.Kind);
        Assert.Equal("hi", outcome.LanguageCode);
    }

    public static bool LiveEnabled => Environment.GetEnvironmentVariable("SAYWHAT_RUN_INTEGRATION") == "1";

    private static readonly Dictionary<string, string> TargetSamples = new(StringComparer.Ordinal)
    {
        ["en"] = "Is anyone heading to the market tonight, we need more hands for the fleet",
        ["af"] = "Ons ontmoet mekaar vanaand by die vergaderpunt en vlieg saam na die teiken",
        ["ar"] = "سنلتقي الليلة في نقطة التجمع ثم ننطلق معا نحو الهدف",
        ["cs"] = "Dnes večer se sejdeme na shromaždišti a společně poletíme k cíli",
        ["da"] = "Er der nogen der vil med ud og flyve i aften, vi mangler folk til flåden",
        ["de"] = "Wir treffen uns heute Abend am Sammelpunkt und fliegen gemeinsam zum Ziel",
        ["es"] = "Nos vemos esta noche en el punto de encuentro antes de salir todos juntos",
        ["fi"] = "Tapaamme tänä iltana kokoontumispaikalla ja lennämme yhdessä kohteeseen",
        ["fr"] = "Nous nous retrouvons ce soir au point de rassemblement avant de partir ensemble",
        ["hi"] = "आज रात हम मिलने की जगह पर इकट्ठा होंगे और साथ में लक्ष्य की ओर चलेंगे",
        ["hu"] = "Ma este a gyülekezőhelyen találkozunk, és együtt repülünk a célponthoz",
        ["id"] = "Malam ini kita berkumpul di titik pertemuan lalu terbang bersama ke tujuan",
        ["it"] = "Stasera ci troviamo al punto di raccolta e voliamo insieme verso l'obiettivo",
        ["nl"] = "We verzamelen vanavond op het afgesproken punt en vliegen samen naar het doel",
        ["ro"] = "Ne întâlnim diseară la punctul de adunare și zburăm împreună spre țintă",
        ["ru"] = "Мы встречаемся сегодня вечером на точке сбора и летим вместе к цели",
        ["sv"] = "Vi träffas i kväll vid samlingsplatsen och flyger tillsammans till målet",
        ["uk"] = "Сьогодні ввечері ми зустрінемося на місці збору та полетимо разом до цілі",
        ["vi"] = "Tối nay chúng ta gặp nhau ở điểm tập kết rồi cùng bay đến mục tiêu",
        ["zh"] = "今晚我们在集合地点见面然后一起前往目的地，请大家提前做好准备工作",
    };

    [Fact]
    public void TargetSamples_CoverEverySelectableTargetWithLongEnoughText()
    {
        Assert.Equal(SettingsLanguages.SelectableTargets.Order(StringComparer.Ordinal), TargetSamples.Keys.Order(StringComparer.Ordinal));
        Assert.All(TargetSamples.Values, sample => Assert.True(sample.Length >= 25, sample));
    }

    [Fact(Skip = "set SAYWHAT_RUN_INTEGRATION=1 to run the live detector checks", SkipUnless = nameof(LiveEnabled), SkipType = typeof(LanguageDetectionTests))]
    public async Task Live_EverySelectableTargetIsDetectedAsItself()
    {
        var fixture = new FastTextModelFixture();
        try
        {
            await fixture.InitializeAsync();
            using var detector = new FastTextLanguageDetector(fixture.ModelPath);
            var failures = new List<string>();

            foreach (var (language, sample) in TargetSamples)
            {
                var outcome = DetectionRunner.Run(sample, language, detector, true);
                if (outcome.Kind != DetectionOutcomeKind.SameLanguage)
                {
                    failures.Add($"{language}: {outcome.LanguageCode ?? "unknown"} {outcome.Confidence:0.00}");
                }
            }

            Assert.Empty(failures);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact(Skip = "set SAYWHAT_RUN_INTEGRATION=1 to run the live detector checks", SkipUnless = nameof(LiveEnabled), SkipType = typeof(LanguageDetectionTests))]
    public async Task Live_ShortCyrillicLinesAreNeverBelarusianBulgarianOrMacedonian()
    {
        var fixture = new FastTextModelFixture();
        try
        {
            await fixture.InitializeAsync();
            using var detector = new FastTextLanguageDetector(fixture.ModelPath);
            string[] lines = ["привет", "привет всем", "где вы", "я иду", "не надо", "все на гейт", "кто в флоте", "спасибо за помощь"];

            Assert.True(detector.IsReady);
            foreach (var line in lines)
            {
                var code = detector.Detect(line).LanguageCode;

                Assert.False(code is "be" or "bg" or "mk", $"{line}: {code}");
                Assert.True(code is "ru" or "uk", $"{line}: {code ?? "unknown"}");
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("안녕하세요 친구", "ko")]
    [InlineData("こんにちは 友達", "ja")]
    [InlineData("你好 朋友", "zh")]
    [InlineData("γεια σου φίλε", "el")]
    [InlineData("สวัสดีเพื่อน", "th")]
    public void DecidedScripts_NeverReachTheDetector(string text, string language)
    {
        var detector = new StandInDetector("en", 0.99);

        var outcome = Run(text, detector, target: "de");

        Assert.Equal(0, detector.Calls);
        Assert.Equal(DetectionOutcomeKind.Detected, outcome.Kind);
        Assert.Equal(language, outcome.LanguageCode);
    }

    [Fact]
    public void DecidedScriptMatchingTheTarget_IsSameLanguage()
    {
        var outcome = Run("안녕하세요 친구", new StandInDetector("en", 0.9), target: "ko");

        Assert.Equal(DetectionOutcomeKind.SameLanguage, outcome.Kind);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("https://example.com 42")]
    [InlineData("")]
    public void NoLetters_NeverReachesTheDetector(string text)
    {
        var detector = new StandInDetector("en", 0.99);

        var outcome = Run(text, detector);

        Assert.Equal(0, detector.Calls);
        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }

    [Fact]
    public void TranslationOff_DoesNotCallTheDetector()
    {
        var detector = new StandInDetector("de", 0.99);

        var outcome = Run("hallo mein freund", detector, translation: false);

        Assert.Equal(0, detector.Calls);
        Assert.Equal(DetectionOutcomeKind.NotRun, outcome.Kind);
    }

    [Fact]
    public void SetAsideText_IsRemovedBeforeDetection()
    {
        var detector = new StandInDetector("de", 0.9);

        Run("Vargur 12 hallo https://example.com", detector, ships: ["Vargur"]);

        Assert.Equal("hallo", detector.LastText);
    }

    [Fact]
    public void NotReadyDetector_IsUnknown()
    {
        var detector = new StandInDetector("de", 0.9, ready: false);

        var outcome = Run("hallo mein freund", detector);

        Assert.Equal(0, detector.Calls);
        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }
}
