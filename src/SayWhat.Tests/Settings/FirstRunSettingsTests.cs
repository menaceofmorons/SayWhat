using System.Text.Json.Nodes;
using SayWhat.Core.Settings;

namespace SayWhat.Tests.Settings;

public sealed class FirstRunSettingsTests : IDisposable
{
    private readonly SettingsFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void LoadOrCreate_WritesEveryFieldWithDefaults()
    {
        var document = _folder.FirstRunDocument();

        var expected = JsonNode.Parse(
            $$"""
            {
              "schemaVersion": 1,
              "general": {
                "targetLanguage": "en",
                "shipNameLanguage": "en",
                "eveLogFolder": {{Quote(_folder.Path)}},
                "sayWhatLogFolder": {{Quote(_folder.DefaultLogFolder)}},
                "modelFolder": {{Quote(_folder.DefaultModelFolder)}}
              },
              "view": { "theme": "dark", "textSize": 100, "alwaysOnTop": false },
              "behaviour": { "catchUpPopUp": true, "defaultCatchUpMinutes": 15, "pauseOnSystemJump": true },
              "engines": [ { "name": "Lite", "type": "lite", "requestTimeout": 20 } ],
              "routingRules": { "languageToEngine": [], "capHitActions": [], "latencySwitching": [] },
              "thresholds": {
                "detectionConfidenceCutoff": 0.5,
                "maximumWait": 30,
                "queueLength": 200,
                "drainTimeout": 10,
                "modelIdleTimeout": 10,
                "memoryCeiling": 800,
                "shortDownloadPauseThreshold": 5,
                "automaticCleanUp": true,
                "modelCleanUpPeriod": 90,
                "diagnosticsCleanUpAge": 30
              }
            }
            """);
        Assert.True(JsonNode.DeepEquals(expected, document), document.ToJsonString());
    }

    [Theory]
    [InlineData("zh-TW", "zh")]
    [InlineData("de-AT", "de")]
    [InlineData("ja-JP", "en")]
    public void LoadOrCreate_TakesTargetLanguageFromDisplayLanguage(string display, string target)
    {
        var settings = _folder.Service(display).LoadOrCreate();

        Assert.Equal(target, settings.General.TargetLanguage);
        Assert.Equal(target, _folder.Service().Load().General.TargetLanguage);
    }

    [Fact]
    public void LoadOrCreate_KeepsAnExistingFile()
    {
        _folder.Service("de-DE").LoadOrCreate();
        var written = File.ReadAllText(_folder.SettingsFile);

        var settings = _folder.Service("fr-FR").LoadOrCreate();

        Assert.Equal("de", settings.General.TargetLanguage);
        Assert.Equal(written, File.ReadAllText(_folder.SettingsFile));
    }

    [Fact]
    public void LoadOrCreate_DoesNotReplaceAnInvalidFile()
    {
        _folder.Put("{");

        Assert.Throws<SettingsException>(() => _folder.Service().LoadOrCreate());
        Assert.Equal("{", File.ReadAllText(_folder.SettingsFile));
    }

    private static string Quote(string value) => JsonValue.Create(value)!.ToJsonString();
}
