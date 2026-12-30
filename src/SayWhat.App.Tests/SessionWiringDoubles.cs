using System.Collections.Concurrent;
using System.IO;
using System.Text;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;

namespace SayWhat.App.Tests;

internal sealed class HeldLogs : ILogLockProbe
{
    private readonly ConcurrentDictionary<string, bool> held = new(StringComparer.OrdinalIgnoreCase);

    public void Hold(string path) => held[path] = true;

    public void Release(string path) => held[path] = false;

    public LogLockState Probe(string path) =>
        held.TryGetValue(path, out var isHeld) && isHeld ? LogLockState.Held : LogLockState.NotHeld;
}

internal sealed class StandInEngine : IEngine
{
    private readonly TaskCompletionSource answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentQueue<string> Requests { get; } = new();

    public bool Holds { get; init; }

    public EngineDescription Describe() => new("Stand-in", EngineLocality.Local, "characters", false, 1);

    public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation) =>
        Task.FromResult<PrepareResult>(new PrepareResult.Ready());

    public async Task<TranslationResult> Translate(
        string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation)
    {
        Requests.Enqueue(protectedText);
        if (Holds)
        {
            await answer.Task.WaitAsync(cancellation);
        }

        return TranslationResult.Success("EN:" + protectedText);
    }

    public Task Release() => Task.CompletedTask;
}

internal sealed class StandInDetector : ILanguageDetector
{
    public bool IsReady => true;

    public DetectionResult Detect(string text) => new("ru", 0.99, TextScript.Latin);
}

internal sealed class NoCatalogue : SayWhat.Core.Downloads.ILiteModelCatalogue
{
    public Task<long?> FindSizeAsync(LanguagePair pair, CancellationToken cancellation) => Task.FromResult<long?>(null);
}

internal sealed class TinySde : ISdeSource
{
    private static readonly string[] Languages = ["de", "en", "es", "fr", "ja", "ko", "ru", "zh"];

    public Stream Open(string table)
    {
        var names = "{" + string.Join(",", Languages.Select(code => $"\"{code}\":\"Name-{code}\"")) + "}";
        var lines = table switch
        {
            "_sde" => "{\"key\":\"sde\",\"buildNumber\":1,\"releaseDate\":\"2026-11-20T16:58:26Z\"}",
            "translationLanguages" => string.Join("\n", Languages.Select(code => $"{{\"language\":\"{code}\",\"name\":\"{code}\"}}")),
            "groups" => "{\"groupID\":25,\"categoryID\":6,\"name\":{\"en\":\"Frigate\"}}",
            "types" => $"{{\"typeID\":600,\"groupID\":25,\"name\":{names}}}",
            "mapSolarSystems" => $"{{\"solarSystemID\":30000000,\"name\":{names}}}",
            _ => throw new ArgumentOutOfRangeException(nameof(table)),
        };
        return new MemoryStream(Encoding.UTF8.GetBytes(lines + "\n"));
    }
}
