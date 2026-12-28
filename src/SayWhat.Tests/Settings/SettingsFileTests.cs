using System.Text;
using SayWhat.Core.Settings;

namespace SayWhat.Tests.Settings;

public sealed class SettingsFileTests : IDisposable
{
    private readonly SettingsFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void SaveThenLoad_RoundTripsEveryOptionalFieldAndRule()
    {
        var service = _folder.Service();
        var settings = service.LoadOrCreate() with
        {
            Engines =
            [
                new("Lite", EngineType.Lite, 20),
                new(
                    "DeepL Free",
                    EngineType.CloudTranslation,
                    15,
                    Connector: "deepl",
                    CredentialReference: "SayWhat:DeepL Free",
                    Cap: new EngineCap(500_000, CapUnit.Characters, CapPeriod.Month, 13)),
                new(
                    "Home Ollama",
                    EngineType.SelfHosted,
                    20,
                    Connector: "openaiCompatible",
                    Address: "http://192.168.1.20:11434",
                    Model: "modèle",
                    Cap: new EngineCap(10, CapUnit.Requests, CapPeriod.Day)),
            ],
            RoutingRules = new RoutingRules(
                [new LanguageRule(["ru", "uk"], "DeepL Free", ["Home Ollama", "Lite"])],
                [new CapHitRule("DeepL Free", CapHitAction.MoveDownChain)],
                [new LatencyRule("Home Ollama", 4)]),
        };

        service.Save(settings);
        var written = File.ReadAllText(_folder.SettingsFile);
        var loaded = service.Load();
        service.Save(loaded);

        Assert.Equal(written, File.ReadAllText(_folder.SettingsFile));
        Assert.Equal(settings.Engines, loaded.Engines);
        Assert.Equal(["ru", "uk"], loaded.RoutingRules.LanguageToEngine[0].Languages);
        Assert.Equal(["Home Ollama", "Lite"], loaded.RoutingRules.LanguageToEngine[0].Fallback);
        Assert.Equal(settings.RoutingRules.CapHitActions, loaded.RoutingRules.CapHitActions);
        Assert.Equal(settings.RoutingRules.LatencySwitching, loaded.RoutingRules.LatencySwitching);
        Assert.Equal(settings.Thresholds, loaded.Thresholds);
        Assert.False(File.Exists(_folder.SettingsFile + ".tmp"));
    }

    [Fact]
    public void Save_InvalidSettingsLeaveTheFileUnchanged()
    {
        var service = _folder.Service();
        var settings = service.LoadOrCreate();
        var written = File.ReadAllText(_folder.SettingsFile);

        var error = Assert.Throws<SettingsException>(() =>
            service.Save(settings with { General = settings.General with { TargetLanguage = "ja" } }));

        Assert.Equal("general.targetLanguage", error.Field);
        Assert.Equal(written, File.ReadAllText(_folder.SettingsFile));
    }

    [Fact]
    public void Save_FailedWriteLeavesTheFileUnchanged()
    {
        var service = _folder.Service();
        var settings = service.LoadOrCreate();
        var written = File.ReadAllText(_folder.SettingsFile);
        Directory.CreateDirectory(_folder.SettingsFile + ".tmp");

        Assert.ThrowsAny<Exception>(() => service.Save(settings with { Engines = [] }));
        Assert.Equal(written, File.ReadAllText(_folder.SettingsFile));
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public void Load_AcceptsAByteOrderMark(string encoding)
    {
        var service = _folder.Service();
        service.LoadOrCreate();
        File.WriteAllText(_folder.SettingsFile, File.ReadAllText(_folder.SettingsFile), Encoding.GetEncoding(encoding));

        Assert.Equal("en", service.Load().General.TargetLanguage);
    }

    [Fact]
    public void Load_UpgradesAnOlderSchemaInMemory()
    {
        var current = _folder.FirstRunDocument();
        current.Remove("view");
        var older = current.ToJsonString();
        _folder.Put(older);

        var view = SettingsNodeFrom("""{ "theme": "light", "textSize": 90, "alwaysOnTop": true }""");
        var settings = SettingsReader.Read(older, [root => root.Members.Add(new SettingsMember("view", root.Line, view))]);

        Assert.Equal(ViewTheme.Light, settings.View.Theme);
        Assert.Equal(older, File.ReadAllText(_folder.SettingsFile));
    }

    private static SettingsNode SettingsNodeFrom(string json) => SettingsNode.Parse(json);
}
