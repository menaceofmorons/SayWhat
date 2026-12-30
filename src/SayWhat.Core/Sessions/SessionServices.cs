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
