using SayWhat.Core.LanguageDetection;
using SayWhat.Platform.Windows;

namespace SayWhat.Tests;

public class CommonEnglishTests(FastTextModelFixture fixture) : IClassFixture<FastTextModelFixture>
{
    private sealed class GermanDetector(bool ready = true) : ILanguageDetector
    {
        public int Calls { get; private set; }

        public bool IsReady => ready;

        public DetectionResult Detect(string text)
        {
            Calls++;
            return new DetectionResult("de", 0.99, TextScript.Latin);
        }
    }

    [Theory]
    [InlineData("test")]
    [InlineData("wait")]
    [InlineData("nope")]
    [InlineData("im back")]
    [InlineData("I'm back")]
    [InlineData("I’M BACK")]
    [InlineData("don't")]
    [InlineData("dont")]
    [InlineData("die")]
    [InlineData("no")]
    [InlineData("was")]
    [InlineData("son")]
    [InlineData("<color=0xff00ff00>wait</color>")]
    [InlineData("wait https://example.com/gracias")]
    [InlineData("wait www.example.com/gracias")]
    public void LineOfCommonWordsOnly_IsEnglishWithoutTheDetector(string text)
    {
        var detector = new GermanDetector();

        var outcome = DetectionRunner.Run(text, "en", detector, true);

        Assert.Equal(new DetectionOutcome(DetectionOutcomeKind.SameLanguage, "en", 1), outcome);
        Assert.Equal(0, detector.Calls);
    }

    [Theory]
    [InlineData("oui")]
    [InlineData("que")]
    [InlineData("gut")]
    [InlineData("gracias")]
    [InlineData("merci")]
    [InlineData("bonjour")]
    [InlineData("bon courage")]
    [InlineData("je suis mort")]
    [InlineData("danke")]
    [InlineData("bom dia")]
    [InlineData("Guten Morgen")]
    [InlineData("wait gracias")]
    [InlineData("c'est")]
    [InlineData("wait привет")]
    [InlineData("ok <3 te quiero mucho >.<")]
    [InlineData("super <3 merci les gars >_<")]
    [InlineData("hi <3 danke euch allen ->")]
    [InlineData("hi <u te quiero mucho >_<")]
    public void LineWithAnyOtherWord_GoesToTheDetector(string text)
    {
        var detector = new GermanDetector();

        DetectionRunner.Run(text, "en", detector, true);

        Assert.Equal(1, detector.Calls);
    }

    [Theory]
    [InlineData("o7 ^^ ??")]
    [InlineData("I’m here, don't wait!", "i'm", "here", "don't", "wait")]
    [InlineData("'quoted' rock'n'roll", "quoted", "rock'n'roll")]
    [InlineData("<b>warp</b> to https://example.com/a?b=c now", "warp", "to", "now")]
    public void Words_AreLowerCaseRunsOfLettersWithInnerApostrophes(string text, params string[] words)
    {
        Assert.Equal(words.Length == 0 ? ["o"] : words, CommonEnglish.WordsOf(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?! ...")]
    [InlineData("https://example.com")]
    public void LineWithNoWord_IsNotCommonEnglish(string text)
    {
        Assert.False(CommonEnglish.IsWholeLine(text));
    }

    [Fact]
    public void CommonEnglishLine_WithAnotherTarget_IsDetectedAsEnglish()
    {
        var outcome = DetectionRunner.Run("wait", "de", new GermanDetector(), true);

        Assert.Equal(new DetectionOutcome(DetectionOutcomeKind.Detected, "en", 1), outcome);
    }

    [Fact]
    public void CommonEnglishLine_WithTheDetectorNotReady_IsUnknown()
    {
        var outcome = DetectionRunner.Run("wait", "en", new GermanDetector(ready: false), true);

        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }

    [Theory]
    [InlineData("test")]
    [InlineData("wait")]
    [InlineData("nope")]
    [InlineData("im back")]
    [InlineData("I'm back")]
    [InlineData("die")]
    [InlineData("no")]
    [InlineData("was")]
    [InlineData("son")]
    public void ShortEnglishLine_IsPlainWithTheRealModel(string text)
    {
        using var detector = new FastTextLanguageDetector(fixture.ModelPath);

        var outcome = DetectionRunner.Run(text, "en", detector, true);

        Assert.Equal(DetectionOutcomeKind.SameLanguage, outcome.Kind);
    }

    [Fact]
    public void LineWithAPrunedWord_IsNotTakenForAnotherLanguage()
    {
        using var detector = new FastTextLanguageDetector(fixture.ModelPath);

        var outcome = DetectionRunner.Run("sell ore", "en", detector, true);

        Assert.DoesNotContain("ore", CommonEnglish.Words);
        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }

    [Theory]
    [InlineData("oui")]
    [InlineData("que")]
    [InlineData("gut")]
    [InlineData("gracias")]
    [InlineData("merci")]
    [InlineData("bonjour")]
    [InlineData("bon courage")]
    [InlineData("je suis mort")]
    public void ShortForeignLine_IsNotEnglishWithTheRealModel(string text)
    {
        using var detector = new FastTextLanguageDetector(fixture.ModelPath);

        var outcome = DetectionRunner.Run(text, "en", detector, true);

        Assert.NotEqual("en", outcome.LanguageCode);
    }

    [Theory]
    [InlineData("danke")]
    [InlineData("bom dia")]
    [InlineData("Guten Morgen")]
    public void AcceptedLossOfTheEndOfLineMarker_IsUnknown(string text)
    {
        using var detector = new FastTextLanguageDetector(fixture.ModelPath);

        var outcome = DetectionRunner.Run(text, "en", detector, true);

        Assert.Equal(DetectionOutcomeKind.Unknown, outcome.Kind);
    }
}
