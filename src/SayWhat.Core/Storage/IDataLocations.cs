namespace SayWhat.Core.Storage;

public interface IDataLocations
{
    string SettingsFile { get; }

    string StateDatabase { get; }

    string DefaultModelFolder { get; }

    string DefaultLogFolder { get; }
}
