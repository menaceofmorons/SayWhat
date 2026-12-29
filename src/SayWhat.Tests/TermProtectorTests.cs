using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SayWhat.Core.Engines;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.TermProtection;
using SayWhat.Engines.Lite;

namespace SayWhat.Tests;

public sealed class TermProtectorTests : IDisposable
{
    private const string RunVariable = "SAYWHAT_RUN_SURVIVAL";
    private const string OutputVariable = "SAYWHAT_MEASUREMENT_OUTPUT";

    private static readonly string[] RussianLines =
    [
        "Всем привет, есть кто живой?",
        "В локале 5 красных.",
        "Мне нужно 3 минуты.",
        "Продаю 200 единиц руды по 15 за штуку.",
        "Они в 2 прыжках от нас, будьте осторожны.",
        "Вчера в 21:30 мы потеряли 12 кораблей и ещё 3 капсулы.",
        "Сбор в 19:00, выходим через 10 минут.",
        "Смотри сюда: {0}",
        "{0} полон торговцев.",
        "Встретимся в {0} через 5 минут.",
        "Прочитай {0} перед вылетом.",
        "Я видел 4 врага возле {0}, не прыгайте.",
        "Лети в {0}, потом в {1}.",
        "Цены тут {0}, а тут {1}, разница 30 процентов.",
        "Пожалуйста, прочитай {0} и {1}; встреча будет через 45 минут.",
        "Вчера в 21:30 мы пристыковались у {0}, затем флот прыгнул к {1}, прежде чем кто-либо успел предупредить о засаде у врат.",
        "Отчёт [3] уже у командира.",
        "Смотри пункт [1] и пункт [2].",
        "Канал [5] открыт для всех желающих.",
        "Нас [12] человек, ждём ещё 3.",
    ];

    private static readonly Route[] Routes =
    [
        new("en", ["ru-en"]),
        new("de", ["ru-en", "en-de"]),
        new("es", ["ru-en", "en-es"]),
        new("fr", ["ru-en", "en-fr"]),
    ];

    private readonly string directory = Path.Combine(Path.GetTempPath(), "saywhat-protector-" + Guid.NewGuid().ToString("N"));

    public TermProtectorTests() => Directory.CreateDirectory(directory);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Theory]
    [InlineData("отчёт [3] готов", new[] { "3" })]
    [InlineData("[1] и [ 2 ] из 10", new[] { "1", "2", "10" })]
    [InlineData("see [[7]] now", new[] { "7" })]
    [InlineData("【4】", new[] { "4" })]
    public void TokenLikeTextAloneIsSentUnchanged(string text, string[] digits)
    {
        var line = TermProtector.Protect(text, "ru", "en");

        Assert.Equal(text, line.Text);
        Assert.Empty(line.Items);
        Assert.Equal(digits, line.DigitSequences);
    }

    [Theory]
    [InlineData("report [3] ready")]
    [InlineData("report (3) ready")]
    [InlineData("report [[3]] ready")]
    [InlineData("report 3 ready")]
    public void BracketedNumberInReplyIsNotATokenWhenLineHasNoItem(string reply)
    {
        var line = TermProtector.Protect("отчёт [3] готов", "ru", "en");
        var result = TermProtector.Restore(line, reply);

        Assert.True(result.IsSuccess, result.Error?.Detail);
        Assert.Equal(reply, result.Text);
    }

    [Theory]
    [InlineData("report ready")]
    [InlineData("report [3] ready [3]")]
    public void DigitCheckAppliesToTokenLikeTextAlone(string reply)
    {
        var line = TermProtector.Protect("отчёт [3] готов", "ru", "en");

        Assert.Equal(EngineErrorCategory.BadResponse, TermProtector.Restore(line, reply).Error!.Category);
    }

    [Fact]
    public void DigitsOfTokenLikeTextAreRestoredInOrder()
    {
        var line = TermProtector.Protect("[3] и 12", "ru", "ar");

        Assert.Equal("[3] و 12", TermProtector.Restore(line, "[٣] و ١٢").Text);
    }

    [Theory]
    [InlineData("отчёт [3] на https://a.b")]
    [InlineData("[3] <url=showinfo:587//1>Rifter</url>")]
    public void TokenLikeTextWithALinkOrUrlIsProtectedAndRestoredAsWritten(string text)
    {
        var line = TermProtector.Protect(text, "ru", "en");

        Assert.Equal(2, line.Items.Count);
        Assert.Contains("[3]", line.Items);
        Assert.DoesNotContain("3", line.Text.Replace(TermProtector.FormatToken(0), "", StringComparison.Ordinal).Replace(TermProtector.FormatToken(1), "", StringComparison.Ordinal));
        Assert.Empty(line.DigitSequences);
        Assert.Equal(text, TermProtector.Restore(line, line.Text).Text);
    }

    [Theory]
    [InlineData("【0】")]
    [InlineData("【1】")]
    [InlineData("【7】")]
    [InlineData("〚0〛")]
    [InlineData("〚1〛")]
    [InlineData("〚7〛")]
    public void WideBracketTokenLikeTextWithAUrlIsProtectedAndRestoredAsWritten(string tokenLike)
    {
        var text = $"{tokenLike} hi http://a.b";

        var line = TermProtector.Protect(text, "zh", "en");

        Assert.Equal("[[0]] hi [[1]]", line.Text);
        Assert.Equal([tokenLike, "http://a.b"], line.Items);
        Assert.Empty(line.DigitSequences);
        var result = TermProtector.Restore(line, line.Text);
        Assert.True(result.IsSuccess, result.Error?.Detail);
        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void TokenLikeTextWithASystemNameIsProtectedAndRestoredAsWritten()
    {
        var path = Path.Combine(directory, "reference.db");
        new SdeImporter(SyntheticSde.Create(), new SdeImportOptions { MinimumShipTypes = 1, MinimumSolarSystems = 1 }).Import(path, TestContext.Current.CancellationToken);
        var database = new ReferenceDatabase(path);
        var system = database.SystemNames("en")[0];
        var text = $"[3] {system} 5";

        var line = TermProtector.Protect(text, "en", "de", database);

        Assert.Equal("[[0]] [[1]] 5", line.Text);
        Assert.Equal(["[3]", system], line.Items);
        Assert.Equal(["5"], line.DigitSequences);
        Assert.Equal(text, TermProtector.Restore(line, line.Text).Text);
    }

    [Fact]
    public async Task Russian_token_and_digit_loss_through_Lite()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(RunVariable) == "1", "survival run not requested");
        var translators = new Dictionary<string, ILitePairTranslator>();
        try
        {
            foreach (var pair in Routes.SelectMany(route => route.Models).Distinct())
            {
                var files = await ModelTestCache.TryGetAllAsync(pair, LiteEngine.RequiredFiles.ToArray());
                Assert.SkipUnless(files is not null, $"model cache lacks {pair}");
                translators[pair] = LitePairTranslator.Load(Path.GetDirectoryName(files![LiteEngine.SourceTokeniserFile])!);
            }

            var report = new StringBuilder("# Russian source: token and digit loss through Lite").AppendLine().AppendLine();
            report.AppendLine("| Route | Lines | Accepted | Token lines | Tokens sent | Tokens intact | Token lines repaired | Token lines rejected | Digit lines | Digit lines intact | Digit lines reordered or rewritten | Digit lines lost | [n]-only lines accepted |");
            report.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |");
            var samples = new StringBuilder();
            foreach (var route in Routes)
            {
                var outcomes = RussianLines.Select(template => Measure(route, template, translators)).ToList();
                var tokenLines = outcomes.Where(o => o.TokensSent > 0).ToList();
                var digitLines = outcomes.Where(o => o.HasDigits).ToList();
                var bracketOnly = outcomes.Where(o => o.BracketOnly).ToList();
                report.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"| ru>{route.Target} ({string.Join(">", route.Models)}) | {outcomes.Count} | {outcomes.Count(o => o.Accepted)} | {tokenLines.Count} | {tokenLines.Sum(o => o.TokensSent)} | {tokenLines.Sum(o => o.TokensIntact)} | {tokenLines.Count(o => !o.TokenRejected && o.TokensIntact < o.TokensSent)} | {tokenLines.Count(o => o.TokenRejected)} | {digitLines.Count} | {digitLines.Count(o => o.Digits == DigitResult.Intact)} | {digitLines.Count(o => o.Digits == DigitResult.Rewritten)} | {digitLines.Count(o => o.Digits == DigitResult.Lost)} | {bracketOnly.Count(o => o.Accepted)}/{bracketOnly.Count} |"));
                foreach (var outcome in outcomes.Where(o => !o.Accepted))
                {
                    samples.AppendLine($"- ru>{route.Target}: `{outcome.Source}` -> `{outcome.Output}`");
                }
            }

            report.AppendLine().AppendLine("## Rejected replies").AppendLine().Append(samples);
            var output = Environment.GetEnvironmentVariable(OutputVariable) ?? Path.Combine(Path.GetTempPath(), "saywhat-measurement");
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(Path.Combine(output, "term-protection-russian.md"), report.ToString(), TestContext.Current.CancellationToken);
        }
        finally
        {
            foreach (var translator in translators.Values)
            {
                translator.Dispose();
            }
        }
    }

    private static Outcome Measure(Route route, string template, Dictionary<string, ILitePairTranslator> translators)
    {
        var source = Regex.Replace(template, @"\{(\d)\}", match => $"https://example.com/{match.Groups[1].Value}");
        var line = TermProtector.Protect(source, "ru", route.Target);
        var output = line.Text;
        foreach (var model in route.Models)
        {
            output = translators[model].Translate(output);
        }

        var restored = TermProtector.Restore(line, output);
        var intact = Enumerable.Range(0, line.Items.Count).Count(i => Regex.Count(output, Regex.Escape(TermProtector.FormatToken(i))) == 1);
        var tokenRejected = restored.Error?.Detail?.Contains("laceholder", StringComparison.Ordinal) == true;
        var stripped = line.Items.Count == 0 ? output : Regex.Replace(output, @"(?:[\[〚【]\s*){1,2}\d+(?:\s*[\]〛】]){1,2}", " ");
        var digits = Regex.Matches(stripped, @"\p{Nd}+").Select(match => match.Value).ToList();
        var digitResult = digits.SequenceEqual(line.DigitSequences) ? DigitResult.Intact
            : digits.Count == line.DigitSequences.Count ? DigitResult.Rewritten
            : DigitResult.Lost;
        var bracketOnly = line.Items.Count == 0 && source.Contains('[', StringComparison.Ordinal);
        return new Outcome(source, output, restored.IsSuccess, line.Items.Count, intact, tokenRejected, line.DigitSequences.Count > 0, digitResult, bracketOnly);
    }

    private enum DigitResult
    {
        Intact,
        Rewritten,
        Lost,
    }

    private sealed record Route(string Target, string[] Models);

    private sealed record Outcome(string Source, string Output, bool Accepted, int TokensSent, int TokensIntact, bool TokenRejected, bool HasDigits, DigitResult Digits, bool BracketOnly);
}
