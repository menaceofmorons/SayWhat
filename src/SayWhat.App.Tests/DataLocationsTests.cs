using System.IO;
using SayWhat.Platform.Windows.Storage;

namespace SayWhat.App.Tests;

public class DataLocationsTests
{
    private static readonly string LocalApplicationData = Path.Combine("C:\\", "Users", "pilot", "AppData", "Local");
    private static readonly string Documents = Path.Combine("C:\\", "Users", "pilot", "Documents");

    private readonly WindowsDataLocations _locations = new(() => LocalApplicationData, () => Documents);

    [Fact]
    public void SettingsFile_IsInLocalApplicationData()
    {
        Assert.Equal(Path.Combine(LocalApplicationData, "SayWhat", "settings.json"), _locations.SettingsFile);
    }

    [Fact]
    public void StateDatabase_IsInLocalApplicationData()
    {
        Assert.Equal(Path.Combine(LocalApplicationData, "SayWhat", "state.db"), _locations.StateDatabase);
    }

    [Fact]
    public void DefaultModelFolder_IsInLocalApplicationData()
    {
        Assert.Equal(Path.Combine(LocalApplicationData, "SayWhat", "Models"), _locations.DefaultModelFolder);
    }

    [Fact]
    public void DefaultLogFolder_IsInDocuments()
    {
        Assert.Equal(Path.Combine(Documents, "SayWhat"), _locations.DefaultLogFolder);
    }

    [Fact]
    public void ParameterlessConstructor_UsesTheUsersFolders()
    {
        var locations = new WindowsDataLocations();
        var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        Assert.Equal(Path.Combine(localApplicationData, "SayWhat", "settings.json"), locations.SettingsFile);
        Assert.Equal(Path.Combine(documents, "SayWhat"), locations.DefaultLogFolder);
    }
}
