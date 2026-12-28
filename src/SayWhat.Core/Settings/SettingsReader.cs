using System.Net;
using System.Net.Sockets;

namespace SayWhat.Core.Settings;

internal static class SettingsReader
{
    private const string SchemaVersionName = "schemaVersion";

    public static AppSettings Read(string json) => Read(json, SettingsSchema.Upgrades);

    public static AppSettings Read(string json, IReadOnlyList<Action<SettingsNode>> upgrades)
    {
        var node = SettingsNode.Parse(json);
        var root = new SettingsField(node, string.Empty);
        if (node.Kind != System.Text.Json.JsonValueKind.Object)
        {
            throw new SettingsException(SettingsProblem.InvalidValue, node.Line, SettingsNode.Document);
        }

        var version = root.Object().Required(SchemaVersionName);
        var found = version.Positive();
        var current = upgrades.Count + 1;
        if (found > current)
        {
            throw version.Invalid();
        }

        foreach (var upgrade in upgrades.Skip(found - 1))
        {
            upgrade(node);
        }

        var document = root.Object(
            SchemaVersionName, "general", "view", "behaviour", "engines", "routingRules", "thresholds");
        var general = ReadGeneral(document.Required("general"));
        var view = ReadView(document.Required("view"));
        var behaviour = ReadBehaviour(document.Required("behaviour"));
        var engines = ReadEngines(document.Required("engines"));
        var rules = ReadRules(document.Required("routingRules"), engines.Select(engine => engine.Name).ToHashSet());
        var thresholds = ReadThresholds(document.Required("thresholds"));
        return new AppSettings(general, view, behaviour, engines, rules, thresholds);
    }

    private static GeneralSettings ReadGeneral(SettingsField field)
    {
        var general = field.Object(
            "targetLanguage", "shipNameLanguage", "eveLogFolder", "sayWhatLogFolder", "modelFolder");
        var target = general.Required("targetLanguage").OneOf(SettingsLanguages.SelectableTargets);
        var shipName = general.Required("shipNameLanguage").OneOf(SettingsLanguages.Client);
        var eveLogFolder = ReadFolder(general.Required("eveLogFolder"));
        var logFolderField = general.Required("sayWhatLogFolder");
        var logFolder = ReadFolder(logFolderField);
        if (string.Equals(Normalise(eveLogFolder), Normalise(logFolder), StringComparison.OrdinalIgnoreCase))
        {
            throw logFolderField.Invalid();
        }

        return new GeneralSettings(target, shipName, eveLogFolder, logFolder, ReadFolder(general.Required("modelFolder")));
    }

    private static string ReadFolder(SettingsField field)
    {
        var folder = field.Text();
        return Path.IsPathFullyQualified(folder) ? folder : throw field.Invalid();
    }

    private static string Normalise(string folder) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private static ViewSettings ReadView(SettingsField field)
    {
        var view = field.Object("theme", "textSize", "alwaysOnTop");
        return new ViewSettings(
            view.Required("theme").Choice<ViewTheme>(),
            view.Required("textSize").Positive(),
            view.Required("alwaysOnTop").Flag());
    }

    private static BehaviourSettings ReadBehaviour(SettingsField field)
    {
        var behaviour = field.Object("catchUpPopUp", "defaultCatchUpMinutes", "pauseOnSystemJump");
        return new BehaviourSettings(
            behaviour.Required("catchUpPopUp").Flag(),
            behaviour.Required("defaultCatchUpMinutes").Positive(),
            behaviour.Required("pauseOnSystemJump").Flag());
    }

    private static List<EngineSettings> ReadEngines(SettingsField field)
    {
        var engines = new List<EngineSettings>();
        foreach (var item in field.Items())
        {
            var engine = ReadEngine(item);
            if (engines.Any(other => other.Name == engine.Name))
            {
                throw item.Object().Required("name").Invalid();
            }

            engines.Add(engine);
        }

        return engines;
    }

    private static EngineSettings ReadEngine(SettingsField field)
    {
        var engine = field.Object();
        var type = engine.Required("type").Choice<EngineType>();
        var (required, optional) = type switch
        {
            EngineType.Lite => (Array.Empty<string>(), Array.Empty<string>()),
            EngineType.LocalSlm => (["connector", "model"], []),
            EngineType.CloudTranslation => (["connector", "credentialReference"], ["address"]),
            EngineType.CloudLlm => (["connector", "model", "credentialReference"], ["address"]),
            _ => (new[] { "connector", "address" }, new[] { "model", "credentialReference" }),
        };
        engine.Allow(["name", "type", "requestTimeout", "cap", .. required, .. optional]);

        string? Read(string name) => required.Contains(name)
            ? engine.Required(name).Text()
            : engine.Optional(name)?.Text();

        var name = engine.Required("name").Text();
        var connector = Read("connector");
        var address = Read("address");
        if (address is not null && !IsAllowedAddress(address))
        {
            throw engine.Required("address").Invalid();
        }

        var cap = engine.Optional("cap");
        return new EngineSettings(
            name,
            type,
            engine.Required("requestTimeout").Positive(),
            connector,
            address,
            Read("model"),
            Read("credentialReference"),
            cap is null ? null : ReadCap(cap));
    }

    private static bool IsAllowedAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        return uri.Scheme == Uri.UriSchemeHttp
            && (uri.IsLoopback
                || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                || IsPrivate(uri));
    }

    private static bool IsPrivate(Uri uri)
    {
        if (uri.HostNameType != UriHostNameType.IPv4
            || !IPAddress.TryParse(uri.Host, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = ip.GetAddressBytes();
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static EngineCap ReadCap(SettingsField field)
    {
        var cap = field.Object("limit", "unit", "period", "anchorDay");
        var limit = cap.Required("limit").PositiveLong();
        var unit = cap.Required("unit").Choice<CapUnit>();
        var period = cap.Required("period").Choice<CapPeriod>();
        var anchor = cap.Optional("anchorDay");
        if (anchor is null)
        {
            return new EngineCap(limit, unit, period);
        }

        var day = anchor.Positive();
        return period == CapPeriod.Month && day <= 31
            ? new EngineCap(limit, unit, period, day)
            : throw anchor.Invalid();
    }

    private static RoutingRules ReadRules(SettingsField field, HashSet<string> engineNames)
    {
        var rules = field.Object("languageToEngine", "capHitActions", "latencySwitching");

        string EngineName(SettingsField name) => engineNames.Contains(name.Text()) ? name.Text() : throw name.Invalid();

        var languageRules = rules.Required("languageToEngine").Items().Select(item =>
        {
            var rule = item.Object("languages", "engine", "fallback");
            var languagesField = rule.Required("languages");
            var languages = languagesField.Items().Select(ReadSourceLanguage).ToList();
            if (languages.Count == 0)
            {
                throw languagesField.Invalid();
            }

            var engine = EngineName(rule.Required("engine"));
            return new LanguageRule(languages, engine, rule.Required("fallback").Items().Select(EngineName).ToList());
        }).ToList();

        var capRules = rules.Required("capHitActions").Items().Select(item =>
        {
            var rule = item.Object("engine", "action");
            return new CapHitRule(EngineName(rule.Required("engine")), rule.Required("action").Choice<CapHitAction>());
        }).ToList();

        var latencyRules = rules.Required("latencySwitching").Items().Select(item =>
        {
            var rule = item.Object("engine", "responseTimeLimit");
            return new LatencyRule(EngineName(rule.Required("engine")), rule.Required("responseTimeLimit").Positive());
        }).ToList();

        return new RoutingRules(languageRules, capRules, latencyRules);
    }

    private static string ReadSourceLanguage(SettingsField field)
    {
        var code = field.Text();
        return code.Length is 2 or 3 && code.All(char.IsAsciiLetterLower) ? code : throw field.Invalid();
    }

    private static ThresholdSettings ReadThresholds(SettingsField field)
    {
        var thresholds = field.Object(
            "detectionConfidenceCutoff",
            "maximumWait",
            "queueLength",
            "drainTimeout",
            "modelIdleTimeout",
            "memoryCeiling",
            "shortDownloadPauseThreshold",
            "automaticCleanUp",
            "modelCleanUpPeriod",
            "diagnosticsCleanUpAge");
        return new ThresholdSettings(
            thresholds.Required("detectionConfidenceCutoff").Fraction(),
            thresholds.Required("maximumWait").Positive(),
            thresholds.Required("queueLength").Positive(),
            thresholds.Required("drainTimeout").Positive(),
            thresholds.Required("modelIdleTimeout").Positive(),
            thresholds.Required("memoryCeiling").Positive(),
            thresholds.Required("shortDownloadPauseThreshold").Positive(),
            thresholds.Required("automaticCleanUp").Flag(),
            thresholds.Required("modelCleanUpPeriod").Positive(),
            thresholds.Required("diagnosticsCleanUpAge").Positive());
    }
}
