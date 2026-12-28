namespace SayWhat.Core.Settings;

public static class SettingsDefaults
{
    public const string LiteEngineName = "Lite";

    public const string ShipNameLanguage = "en";

    public const ViewTheme Theme = ViewTheme.Dark;

    public const int TextSizePercent = 100;

    public const bool AlwaysOnTop = false;

    public const bool CatchUpPopUp = true;

    public const int DefaultCatchUpMinutes = 15;

    public const bool PauseOnSystemJump = true;

    public const int LocalRequestTimeoutSeconds = 20;

    public static ThresholdSettings Thresholds { get; } = new(
        DetectionConfidenceCutoff: 0.5,
        MaximumWaitSeconds: 30,
        QueueLength: 200,
        DrainTimeoutSeconds: 10,
        ModelIdleTimeoutMinutes: 10,
        MemoryCeilingMegabytes: 800,
        ShortDownloadPauseThresholdSeconds: 5,
        AutomaticCleanUp: true,
        ModelCleanUpPeriodDays: 90,
        DiagnosticsCleanUpAgeDays: 30);

    public static AppSettings FirstRun(
        string targetLanguage,
        string eveLogFolder,
        string sayWhatLogFolder,
        string modelFolder) => new(
            new GeneralSettings(targetLanguage, ShipNameLanguage, eveLogFolder, sayWhatLogFolder, modelFolder),
            new ViewSettings(Theme, TextSizePercent, AlwaysOnTop),
            new BehaviourSettings(CatchUpPopUp, DefaultCatchUpMinutes, PauseOnSystemJump),
            [new EngineSettings(LiteEngineName, EngineType.Lite, LocalRequestTimeoutSeconds)],
            RoutingRules.None,
            Thresholds);
}
