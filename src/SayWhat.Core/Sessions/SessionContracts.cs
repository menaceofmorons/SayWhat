using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Settings;

namespace SayWhat.Core.Sessions;

public sealed record SessionServices(
    Func<AppSettings> Settings,
    ILogLockProbe LockProbe,
    IReadOnlyDictionary<string, IEngine> Engines,
    ReferenceDataManager ReferenceData,
    ReferenceDatabase Reference,
    DownloadManager Downloads,
    Func<ILanguageDetector> CreateDetector,
    DiagnosticsLog Diagnostics,
    string SayWhatVersion,
    TimeProvider? Clock = null,
    LogWatcherOptions? WatcherOptions = null);

public sealed record SessionInfo(string Pilot, string ChannelName, string EveLogFilePath, string SessionLogPath);

public sealed record TranslationState(bool Enabled, IReadOnlyList<ReferenceItem> Missing);

public enum BannerKind
{
    MissingComponents,
    UnreadableLines,
}

public sealed record Banner(BannerKind Kind, IReadOnlyList<ReferenceItem> Missing);
