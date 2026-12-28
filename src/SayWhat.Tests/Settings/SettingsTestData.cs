using System.Text.Json.Nodes;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;

namespace SayWhat.Tests.Settings;

internal sealed class StandInDisplayLanguage(string name) : IDisplayLanguage
{
    public string Name { get; } = name;
}

internal sealed class SettingsFolder : IDisposable, IDataLocations, IEveLogFolder
{
    public SettingsFolder()
    {
        Root = Directory.CreateTempSubdirectory("saywhat-settings-").FullName;
    }

    public string Root { get; }

    public string SettingsFile => System.IO.Path.Combine(Root, "data", "settings.json");

    public string StateDatabase => System.IO.Path.Combine(Root, "data", "state.db");

    public string DefaultModelFolder => System.IO.Path.Combine(Root, "data", "Models");

    public string DefaultLogFolder => System.IO.Path.Combine(Root, "SayWhat");

    public string Path => System.IO.Path.Combine(Root, "EVE", "logs", "Chatlogs");

    public SettingsService Service(string displayLanguage = "en-GB") =>
        new(this, this, new StandInDisplayLanguage(displayLanguage));

    public void Put(string json)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(SettingsFile)!);
        File.WriteAllText(SettingsFile, json);
    }

    public JsonObject FirstRunDocument()
    {
        Service().LoadOrCreate();
        return JsonNode.Parse(File.ReadAllText(SettingsFile))!.AsObject();
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
