using SayWhat.Core.LanguageDetection;
using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Pipeline;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.TermProtection;

namespace SayWhat.Tests;

public sealed class ShipNameLanguageTests : IDisposable
{
    private const string Text = "привет Ship0-ru";

    private readonly string root = Directory.CreateTempSubdirectory("saywhat-shipname-").FullName;
    private readonly ReferenceDatabase reference;

    public ShipNameLanguageTests()
    {
        var path = Path.Combine(root, "reference.db");
        new SdeImporter(SyntheticSde.Create(), new SdeImportOptions { MinimumShipTypes = 3, MinimumSolarSystems = 3 })
            .Import(path, TestContext.Current.CancellationToken);
        reference = new ReferenceDatabase(path);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Theory]
    [InlineData("de", "Ship0-de")]
    [InlineData("en", "Ship0")]
    public async Task AClientLanguageTargetIgnoresTheSetting(string target, string expected) =>
        Assert.Equal($"привет {expected}", await TranslateShipName(target, "ja"));

    [Theory]
    [InlineData("ja", "Ship0-ja")]
    [InlineData("fr", "Ship0-fr")]
    public async Task AnotherTargetUsesTheSetting(string setting, string expected) =>
        Assert.Equal($"привет {expected}", await TranslateShipName("nl", setting));

    private async Task<string> TranslateShipName(string target, string setting)
    {
        var handedOff = new List<PendingTranslation>();
        var front = new PipelineFront(
            new SessionLineStore(), new RussianDetector(), reference, target, true, handedOff.Add,
            shipNameLanguage: setting);
        front.Submit(new ParsedLine(
            new LineId(1, 100), "2026.01.01 12:00:00", DateTimeOffset.UnixEpoch, "Pilot", LineKind.OtherPilot, Text));
        await front.DisposeAsync();

        var protectedLine = Assert.Single(handedOff).Protected;
        return TermProtector.Restore(protectedLine, protectedLine.Text).Text!;
    }

    private sealed class RussianDetector : ILanguageDetector
    {
        public bool IsReady => true;

        public DetectionResult Detect(string text) => new("ru", 1, TextScript.Cyrillic);
    }
}
