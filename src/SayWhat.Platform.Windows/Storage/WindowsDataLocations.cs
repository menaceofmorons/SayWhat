using SayWhat.Core.Storage;

namespace SayWhat.Platform.Windows.Storage;

public sealed class WindowsDataLocations : IDataLocations
{
    private const string ProductFolder = "SayWhat";

    private readonly Func<string> _localApplicationDataFolder;
    private readonly Func<string> _documentsFolder;

    public WindowsDataLocations()
        : this(
            () => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            () => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
    {
    }

    public WindowsDataLocations(Func<string> localApplicationDataFolder, Func<string> documentsFolder)
    {
        _localApplicationDataFolder = localApplicationDataFolder;
        _documentsFolder = documentsFolder;
    }

    public string SettingsFile => Path.Combine(ApplicationDataFolder, "settings.json");

    public string StateDatabase => Path.Combine(ApplicationDataFolder, "state.db");

    public string DefaultModelFolder => Path.Combine(ApplicationDataFolder, "Models");

    public string DefaultLogFolder => Path.Combine(_documentsFolder(), ProductFolder);

    private string ApplicationDataFolder => Path.Combine(_localApplicationDataFolder(), ProductFolder);
}
