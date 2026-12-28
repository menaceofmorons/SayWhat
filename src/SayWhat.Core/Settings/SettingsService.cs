using System.Text;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Storage;

namespace SayWhat.Core.Settings;

public sealed class SettingsService
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IDataLocations _locations;
    private readonly IEveLogFolder _eveLogFolder;
    private readonly IDisplayLanguage _displayLanguage;

    public SettingsService(IDataLocations locations, IEveLogFolder eveLogFolder, IDisplayLanguage displayLanguage)
    {
        _locations = locations;
        _eveLogFolder = eveLogFolder;
        _displayLanguage = displayLanguage;
    }

    public AppSettings LoadOrCreate()
    {
        if (File.Exists(_locations.SettingsFile))
        {
            return Load();
        }

        var settings = SettingsDefaults.FirstRun(
            SettingsLanguages.DefaultTarget(_displayLanguage.Name),
            _eveLogFolder.Path,
            _locations.DefaultLogFolder,
            _locations.DefaultModelFolder);
        Write(settings, overwrite: false);
        return settings;
    }

    public AppSettings Load()
    {
        string json;
        try
        {
            using var reader = new StreamReader(_locations.SettingsFile, Utf8, detectEncodingFromByteOrderMarks: true);
            json = reader.ReadToEnd();
        }
        catch (DecoderFallbackException exception)
        {
            throw new SettingsException(SettingsProblem.SyntaxError, 1, SettingsNode.Document, exception);
        }

        return SettingsReader.Read(json);
    }

    public void Save(AppSettings settings) => Write(settings, overwrite: true);

    private void Write(AppSettings settings, bool overwrite)
    {
        var json = SettingsWriter.Write(settings);
        SettingsReader.Read(json);

        var path = Path.GetFullPath(_locations.SettingsFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Utf8.GetBytes(json));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
