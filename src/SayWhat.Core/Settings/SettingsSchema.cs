namespace SayWhat.Core.Settings;

internal static class SettingsSchema
{
    public static IReadOnlyList<Action<SettingsNode>> Upgrades { get; } = [];

    public static int CurrentVersion => Upgrades.Count + 1;
}
