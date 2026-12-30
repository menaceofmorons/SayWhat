using SayWhat.Core.Diagnostics;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Settings;
using SayWhat.Core.Storage;
using SayWhat.Engines;
using SayWhat.Platform.Windows;
using SayWhat.Platform.Windows.LogIngest;

namespace SayWhat.App.Startup;

public sealed record SessionParts(
    ModelServices Models,
    IReadOnlyDictionary<string, IEngine> Engines,
    Func<ILanguageDetector> CreateDetector,
    ILogLockProbe LockProbe,
    LogWatcherOptions? WatcherOptions = null)
{
    public static SessionParts Create(AppSettings settings, StateDatabase state, DiagnosticsLog diagnostics)
    {
        var models = ModelServices.Create(settings.General, state, diagnostics, DetectorLoads);
        var engines = settings.Engines
            .Where(engine => engine.Type == EngineType.Lite)
            .ToDictionary(engine => engine.Name, IEngine (engine) => models.CreateLiteEngine(settings.Thresholds, engine));
        return new SessionParts(
            models,
            engines,
            () => new FastTextLanguageDetector(models.Folder.DetectorPath),
            new WindowsLogLockProbe());
    }

    private static bool DetectorLoads(string path)
    {
        using var detector = new FastTextLanguageDetector(path);
        return detector.IsReady;
    }
}
