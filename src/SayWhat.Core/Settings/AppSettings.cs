namespace SayWhat.Core.Settings;

public sealed record AppSettings(
    GeneralSettings General,
    ViewSettings View,
    BehaviourSettings Behaviour,
    IReadOnlyList<EngineSettings> Engines,
    RoutingRules RoutingRules,
    ThresholdSettings Thresholds);

public sealed record GeneralSettings(
    string TargetLanguage,
    string ShipNameLanguage,
    string EveLogFolder,
    string SayWhatLogFolder,
    string ModelFolder);

public enum ViewTheme
{
    Dark,
    Light,
    FollowWindows,
}

public sealed record ViewSettings(ViewTheme Theme, int TextSizePercent, bool AlwaysOnTop);

public sealed record BehaviourSettings(bool CatchUpPopUp, int DefaultCatchUpMinutes, bool PauseOnSystemJump);

public enum EngineType
{
    Lite,
    LocalSlm,
    CloudTranslation,
    CloudLlm,
    SelfHosted,
}

public enum CapUnit
{
    Characters,
    Words,
    Tokens,
    Requests,
}

public enum CapPeriod
{
    Day,
    Week,
    Month,
}

public sealed record EngineCap(long Limit, CapUnit Unit, CapPeriod Period, int? AnchorDay = null);

public sealed record EngineSettings(
    string Name,
    EngineType Type,
    int RequestTimeoutSeconds,
    string? Connector = null,
    string? Address = null,
    string? Model = null,
    string? CredentialReference = null,
    EngineCap? Cap = null);

public enum CapHitAction
{
    MoveDownChain,
    PassThrough,
    Stop,
}

public sealed record LanguageRule(IReadOnlyList<string> Languages, string Engine, IReadOnlyList<string> Fallback);

public sealed record CapHitRule(string Engine, CapHitAction Action);

public sealed record LatencyRule(string Engine, int ResponseTimeLimitSeconds);

public sealed record RoutingRules(
    IReadOnlyList<LanguageRule> LanguageToEngine,
    IReadOnlyList<CapHitRule> CapHitActions,
    IReadOnlyList<LatencyRule> LatencySwitching)
{
    public static RoutingRules None { get; } = new([], [], []);
}

public sealed record ThresholdSettings(
    double DetectionConfidenceCutoff,
    int MaximumWaitSeconds,
    int QueueLength,
    int DrainTimeoutSeconds,
    int ModelIdleTimeoutMinutes,
    int MemoryCeilingMegabytes,
    int ShortDownloadPauseThresholdSeconds,
    bool AutomaticCleanUp,
    int ModelCleanUpPeriodDays,
    int DiagnosticsCleanUpAgeDays);
