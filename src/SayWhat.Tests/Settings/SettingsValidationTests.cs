using System.Text.Json.Nodes;
using SayWhat.Core.Settings;

namespace SayWhat.Tests.Settings;

public sealed class SettingsValidationTests : IDisposable
{
    private readonly SettingsFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData("dark", ViewTheme.Dark)]
    [InlineData("light", ViewTheme.Light)]
    [InlineData("followWindows", ViewTheme.FollowWindows)]
    public void Load_AcceptsEachThemeAndSavesItBack(string value, ViewTheme theme)
    {
        var document = _folder.FirstRunDocument();
        Set(document, "view.theme", JsonValue.Create(value));
        _folder.Put(document.ToJsonString());

        var settings = _folder.Service().Load();
        _folder.Service().Save(settings);

        Assert.Equal(theme, settings.View.Theme);
        Assert.Equal(theme, _folder.Service().Load().View.Theme);
    }

    [Theory]
    [InlineData("schemaVersion", "2")]
    [InlineData("schemaVersion", "0")]
    [InlineData("general.targetLanguage", "\"ko\"")]
    [InlineData("general.targetLanguage", "\"EN\"")]
    [InlineData("general.shipNameLanguage", "\"it\"")]
    [InlineData("general.modelFolder", "\"\"")]
    [InlineData("general.eveLogFolder", "null")]
    [InlineData("view.theme", "\"blue\"")]
    [InlineData("view.textSize", "0")]
    [InlineData("view.alwaysOnTop", "\"no\"")]
    [InlineData("behaviour.defaultCatchUpMinutes", "-1")]
    [InlineData("engines", "{}")]
    [InlineData("engines[0].type", "\"other\"")]
    [InlineData("engines[0].requestTimeout", "0")]
    [InlineData("thresholds.detectionConfidenceCutoff", "1.01")]
    [InlineData("thresholds.detectionConfidenceCutoff", "-0.1")]
    [InlineData("thresholds.maximumWait", "0")]
    [InlineData("thresholds.queueLength", "1.5")]
    [InlineData("thresholds.memoryCeiling", "99999999999")]
    public void Load_RejectsAnInvalidValue(string field, string value) =>
        AssertRejected(document => Set(document, field, JsonNode.Parse(value)), SettingsProblem.InvalidValue, field);

    [Theory]
    [InlineData("schemaVersion")]
    [InlineData("general")]
    [InlineData("general.targetLanguage")]
    [InlineData("view.textSize")]
    [InlineData("behaviour.catchUpPopUp")]
    [InlineData("engines[0].name")]
    [InlineData("engines[0].requestTimeout")]
    [InlineData("routingRules.capHitActions")]
    [InlineData("thresholds.automaticCleanUp")]
    public void Load_ReportsAMissingField(string field) =>
        AssertRejected(document => Remove(document, field), SettingsProblem.MissingField, field);

    [Theory]
    [InlineData("extra")]
    [InlineData("general.apiKey")]
    [InlineData("engines[0].apiKey")]
    [InlineData("engines[0].connector")]
    [InlineData("thresholds.extra")]
    public void Load_ReportsAnUnknownField(string field) =>
        AssertRejected(document => Set(document, field, "x"), SettingsProblem.UnknownField, field);

    [Fact]
    public void Load_RejectsASayWhatLogFolderEqualToTheEveLogFolder() =>
        AssertRejected(
            document => Set(document, "general.sayWhatLogFolder", _folder.Path.ToUpperInvariant() + Path.DirectorySeparatorChar),
            SettingsProblem.InvalidValue,
            "general.sayWhatLogFolder");

    [Theory]
    [InlineData("general.eveLogFolder", "Logs")]
    [InlineData("general.sayWhatLogFolder", "Logs")]
    [InlineData("general.sayWhatLogFolder", "%USERPROFILE%/Documents/SayWhat")]
    [InlineData("general.sayWhatLogFolder", @"\SayWhat")]
    [InlineData("general.sayWhatLogFolder", "C:SayWhat")]
    [InlineData("general.modelFolder", "Models")]
    public void Load_RejectsAFolderThatIsNotAFullPath(string field, string folder) =>
        AssertRejected(document => Set(document, field, folder), SettingsProblem.InvalidValue, field);

    [Theory]
    [InlineData("cloudTranslation", "credentialReference")]
    [InlineData("cloudLlm", "model")]
    [InlineData("selfHosted", "address")]
    [InlineData("localSlm", "model")]
    public void Load_ReportsAFieldTheEngineTypeNeeds(string type, string missing) =>
        AssertRejected(
            document =>
            {
                var engine = Engine(type);
                engine.Remove(missing);
                Set(document, "engines", new JsonArray(engine));
            },
            SettingsProblem.MissingField,
            $"engines[0].{missing}");

    [Theory]
    [InlineData("https://api.example.com/v2", true)]
    [InlineData("http://localhost:11434", true)]
    [InlineData("http://127.0.0.1", true)]
    [InlineData("http://10.1.2.3", true)]
    [InlineData("http://172.16.0.1", true)]
    [InlineData("http://172.31.255.254", true)]
    [InlineData("http://192.168.0.5:5000", true)]
    [InlineData("http://nas.local", true)]
    [InlineData("http://172.32.0.1", false)]
    [InlineData("http://8.8.8.8", false)]
    [InlineData("http://api.example.com", false)]
    [InlineData("ftp://localhost", false)]
    [InlineData("localhost:11434", false)]
    public void Load_AllowsPlainHttpOnlyOnLocalAddresses(string address, bool allowed)
    {
        var document = _folder.FirstRunDocument();
        var engine = Engine("selfHosted");
        engine["address"] = address;
        document["engines"] = new JsonArray(engine);
        _folder.Put(document.ToJsonString());

        if (allowed)
        {
            Assert.Equal(address, _folder.Service().Load().Engines[0].Address);
        }
        else
        {
            var error = Assert.Throws<SettingsException>(() => _folder.Service().Load());
            Assert.Equal("engines[0].address", error.Field);
        }
    }

    [Theory]
    [InlineData("""{ "limit": 0, "unit": "words", "period": "day" }""", "limit")]
    [InlineData("""{ "limit": 1, "unit": "bytes", "period": "day" }""", "unit")]
    [InlineData("""{ "limit": 1, "unit": "words", "period": "year" }""", "period")]
    [InlineData("""{ "limit": 1, "unit": "words", "period": "month", "anchorDay": 32 }""", "anchorDay")]
    [InlineData("""{ "limit": 1, "unit": "words", "period": "week", "anchorDay": 2 }""", "anchorDay")]
    public void Load_RejectsAnInvalidCap(string cap, string field) =>
        AssertRejected(
            document => Set(document, "engines[0].cap", JsonNode.Parse(cap)),
            SettingsProblem.InvalidValue,
            $"engines[0].cap.{field}");

    [Theory]
    [InlineData("""{ "languageToEngine": [ { "languages": [], "engine": "Lite", "fallback": [] } ] }""", "languageToEngine[0].languages")]
    [InlineData("""{ "languageToEngine": [ { "languages": ["Russian"], "engine": "Lite", "fallback": [] } ] }""", "languageToEngine[0].languages[0]")]
    [InlineData("""{ "languageToEngine": [ { "languages": ["ru"], "engine": "None", "fallback": [] } ] }""", "languageToEngine[0].engine")]
    [InlineData("""{ "languageToEngine": [ { "languages": ["ru"], "engine": "Lite", "fallback": ["None"] } ] }""", "languageToEngine[0].fallback[0]")]
    [InlineData("""{ "capHitActions": [ { "engine": "Lite", "action": "pause" } ] }""", "capHitActions[0].action")]
    [InlineData("""{ "latencySwitching": [ { "engine": "Lite", "responseTimeLimit": 0 } ] }""", "latencySwitching[0].responseTimeLimit")]
    public void Load_RejectsAnInvalidRoutingRule(string rules, string field) =>
        AssertRejected(
            document =>
            {
                foreach (var (name, value) in JsonNode.Parse(rules)!.AsObject())
                {
                    document["routingRules"]![name] = value!.DeepClone();
                }
            },
            SettingsProblem.InvalidValue,
            $"routingRules.{field}");

    [Fact]
    public void Load_RejectsARepeatedEngineName() =>
        AssertRejected(
            document => Set(document, "engines", new JsonArray(Engine("localSlm"), Engine("localSlm"))),
            SettingsProblem.InvalidValue,
            "engines[1].name");

    [Theory]
    [InlineData("{\n  \"schemaVersion\": 1,\n  \"general\": {\n    \"targetLanguage\": en\n  }\n}", 4, "general.targetLanguage")]
    [InlineData("{\n  \"schemaVersion\": 1, // note\n}", 2, null)]
    [InlineData("{\n  \"schemaVersion\": 1,\n}", 3, null)]
    [InlineData("{\n  \"schemaVersion\": 1,\n  \"schemaVersion\": 1\n}", 3, "schemaVersion")]
    [InlineData("", 1, null)]
    public void Load_ReportsASyntaxError(string json, int line, string? field)
    {
        _folder.Put(json);

        var error = Assert.Throws<SettingsException>(() => _folder.Service().Load());

        Assert.Equal(SettingsProblem.SyntaxError, error.Problem);
        Assert.Equal(line, error.Line);
        Assert.Equal(field, error.Field);
        Assert.Equal(json, File.ReadAllText(_folder.SettingsFile));
    }

    [Theory]
    [InlineData("\"targetLanguage\": \"en\"", "\"targetLanguage\": \"xx\"", "general.targetLanguage")]
    [InlineData("\"textSize\": 100", "\"textSize\": 100, \"extra\": 1", "view.extra")]
    [InlineData("\"name\": \"Lite\"", "\"name\": 5", "engines[0].name")]
    public void Load_ReportsTheLineOfTheField(string original, string replacement, string field)
    {
        _folder.Service().LoadOrCreate();
        var lines = File.ReadAllLines(_folder.SettingsFile);
        var index = Array.FindIndex(lines, line => line.Contains(original, StringComparison.Ordinal));
        lines[index] = lines[index].Replace(original, replacement, StringComparison.Ordinal);
        File.WriteAllLines(_folder.SettingsFile, lines);

        var error = Assert.Throws<SettingsException>(() => _folder.Service().Load());

        Assert.Equal(index + 1, error.Line);
        Assert.Equal(field, error.Field);
    }

    private static JsonObject Engine(string type)
    {
        var engine = new JsonObject
        {
            ["name"] = "Other",
            ["type"] = type,
            ["requestTimeout"] = 15,
            ["connector"] = "connector",
        };
        if (type is "cloudTranslation" or "cloudLlm")
        {
            engine["credentialReference"] = "SayWhat:Other";
        }

        if (type is "cloudLlm" or "localSlm")
        {
            engine["model"] = "model";
        }

        if (type == "selfHosted")
        {
            engine["address"] = "http://localhost";
        }

        return engine;
    }

    private void AssertRejected(Action<JsonObject> change, SettingsProblem problem, string field)
    {
        var document = _folder.FirstRunDocument();
        change(document);
        var json = document.ToJsonString(new() { WriteIndented = true });
        _folder.Put(json);

        var error = Assert.Throws<SettingsException>(() => _folder.Service().Load());

        Assert.Equal(problem, error.Problem);
        Assert.Equal(field, error.Field);
        Assert.InRange(error.Line, 1, json.Split('\n').Length);
        Assert.Equal(json, File.ReadAllText(_folder.SettingsFile));
    }

    private static (JsonNode Parent, string Name) Locate(JsonObject document, string field)
    {
        JsonNode parent = document;
        var parts = field.Split('.');
        foreach (var part in parts[..^1])
        {
            var bracket = part.IndexOf('[', StringComparison.Ordinal);
            parent = bracket < 0
                ? parent[part]!
                : parent[part[..bracket]]![int.Parse(part[(bracket + 1)..^1], System.Globalization.CultureInfo.InvariantCulture)]!;
        }

        return (parent, parts[^1]);
    }

    private static void Set(JsonObject document, string field, JsonNode? value)
    {
        var (parent, name) = Locate(document, field);
        parent[name] = value;
    }

    private static void Remove(JsonObject document, string field)
    {
        var (parent, name) = Locate(document, field);
        parent.AsObject().Remove(name);
    }
}
