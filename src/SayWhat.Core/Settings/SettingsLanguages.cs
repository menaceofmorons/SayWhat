namespace SayWhat.Core.Settings;

public static class SettingsLanguages
{
    public const string Fallback = "en";

    public static IReadOnlyList<string> Client { get; } =
        ["en", "de", "es", "fr", "ja", "ko", "ru", "zh"];

    public static IReadOnlyList<string> SelectableTargets { get; } =
        ["en", "af", "ar", "cs", "da", "de", "es", "fi", "fr", "hi", "hu", "id", "it", "nl", "ro", "ru", "sv", "uk", "vi", "zh"];

    public static string DefaultTarget(string displayLanguageName)
    {
        var primary = displayLanguageName.Split('-', '_')[0].ToLowerInvariant();
        return SelectableTargets.Contains(primary) ? primary : Fallback;
    }
}
