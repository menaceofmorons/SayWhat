using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SayWhat.Core.Settings;

internal static class SettingsWriter
{
    private static readonly JsonWriterOptions Options = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Write(AppSettings settings)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Options))
        {
            json.WriteStartObject();
            json.WriteNumber("schemaVersion", SettingsSchema.CurrentVersion);
            WriteGeneral(json, settings.General);
            WriteView(json, settings.View);
            WriteBehaviour(json, settings.Behaviour);
            WriteArray(json, "engines", settings.Engines, WriteEngine);
            WriteRules(json, settings.RoutingRules);
            WriteThresholds(json, settings.Thresholds);
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteGeneral(Utf8JsonWriter json, GeneralSettings general)
    {
        json.WriteStartObject("general");
        json.WriteString("targetLanguage", general.TargetLanguage);
        json.WriteString("shipNameLanguage", general.ShipNameLanguage);
        json.WriteString("eveLogFolder", general.EveLogFolder);
        json.WriteString("sayWhatLogFolder", general.SayWhatLogFolder);
        json.WriteString("modelFolder", general.ModelFolder);
        json.WriteEndObject();
    }

    private static void WriteView(Utf8JsonWriter json, ViewSettings view)
    {
        json.WriteStartObject("view");
        json.WriteString("theme", Name(view.Theme));
        json.WriteNumber("textSize", view.TextSizePercent);
        json.WriteBoolean("alwaysOnTop", view.AlwaysOnTop);
        json.WriteEndObject();
    }

    private static void WriteBehaviour(Utf8JsonWriter json, BehaviourSettings behaviour)
    {
        json.WriteStartObject("behaviour");
        json.WriteBoolean("catchUpPopUp", behaviour.CatchUpPopUp);
        json.WriteNumber("defaultCatchUpMinutes", behaviour.DefaultCatchUpMinutes);
        json.WriteBoolean("pauseOnSystemJump", behaviour.PauseOnSystemJump);
        json.WriteEndObject();
    }

    private static void WriteEngine(Utf8JsonWriter json, EngineSettings engine)
    {
        json.WriteStartObject();
        json.WriteString("name", engine.Name);
        json.WriteString("type", Name(engine.Type));
        WriteOptional(json, "connector", engine.Connector);
        WriteOptional(json, "address", engine.Address);
        WriteOptional(json, "model", engine.Model);
        WriteOptional(json, "credentialReference", engine.CredentialReference);
        json.WriteNumber("requestTimeout", engine.RequestTimeoutSeconds);
        if (engine.Cap is { } cap)
        {
            json.WriteStartObject("cap");
            json.WriteNumber("limit", cap.Limit);
            json.WriteString("unit", Name(cap.Unit));
            json.WriteString("period", Name(cap.Period));
            if (cap.AnchorDay is { } day)
            {
                json.WriteNumber("anchorDay", day);
            }

            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    private static void WriteRules(Utf8JsonWriter json, RoutingRules rules)
    {
        json.WriteStartObject("routingRules");
        WriteArray(json, "languageToEngine", rules.LanguageToEngine, (writer, rule) =>
        {
            writer.WriteStartObject();
            WriteArray(writer, "languages", rule.Languages, (inner, code) => inner.WriteStringValue(code));
            writer.WriteString("engine", rule.Engine);
            WriteArray(writer, "fallback", rule.Fallback, (inner, name) => inner.WriteStringValue(name));
            writer.WriteEndObject();
        });
        WriteArray(json, "capHitActions", rules.CapHitActions, (writer, rule) =>
        {
            writer.WriteStartObject();
            writer.WriteString("engine", rule.Engine);
            writer.WriteString("action", Name(rule.Action));
            writer.WriteEndObject();
        });
        WriteArray(json, "latencySwitching", rules.LatencySwitching, (writer, rule) =>
        {
            writer.WriteStartObject();
            writer.WriteString("engine", rule.Engine);
            writer.WriteNumber("responseTimeLimit", rule.ResponseTimeLimitSeconds);
            writer.WriteEndObject();
        });
        json.WriteEndObject();
    }

    private static void WriteThresholds(Utf8JsonWriter json, ThresholdSettings thresholds)
    {
        json.WriteStartObject("thresholds");
        json.WriteNumber("detectionConfidenceCutoff", thresholds.DetectionConfidenceCutoff);
        json.WriteNumber("maximumWait", thresholds.MaximumWaitSeconds);
        json.WriteNumber("queueLength", thresholds.QueueLength);
        json.WriteNumber("drainTimeout", thresholds.DrainTimeoutSeconds);
        json.WriteNumber("modelIdleTimeout", thresholds.ModelIdleTimeoutMinutes);
        json.WriteNumber("memoryCeiling", thresholds.MemoryCeilingMegabytes);
        json.WriteNumber("shortDownloadPauseThreshold", thresholds.ShortDownloadPauseThresholdSeconds);
        json.WriteBoolean("automaticCleanUp", thresholds.AutomaticCleanUp);
        json.WriteNumber("modelCleanUpPeriod", thresholds.ModelCleanUpPeriodDays);
        json.WriteNumber("diagnosticsCleanUpAge", thresholds.DiagnosticsCleanUpAgeDays);
        json.WriteEndObject();
    }

    private static void WriteArray<T>(
        Utf8JsonWriter json,
        string name,
        IReadOnlyList<T> items,
        Action<Utf8JsonWriter, T> write)
    {
        json.WriteStartArray(name);
        foreach (var item in items)
        {
            write(json, item);
        }

        json.WriteEndArray();
    }

    private static void WriteOptional(Utf8JsonWriter json, string name, string? value)
    {
        if (value is not null)
        {
            json.WriteString(name, value);
        }
    }

    private static string Name<T>(T value)
        where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
