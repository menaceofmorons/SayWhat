using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using SayWhat.Core.Diagnostics;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.LanguageDetection;
using SayWhat.Core.LogIngest;
using SayWhat.Core.Models;
using SayWhat.Core.ReferenceData;
using SayWhat.Core.Storage;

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

    public string? HeldText { get; init; }

    public string? FailedText { get; init; }

    public EngineDescription Describe() => new("Stand-in", EngineLocality.Local, "characters", false, 1);

    public Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation) =>
        Task.FromResult<PrepareResult>(new PrepareResult.Ready());

    public async Task<TranslationResult> Translate(
        string protectedText, string sourceLanguage, string targetLanguage, CancellationToken cancellation)
    {
        Requests.Enqueue(protectedText);
        if (Holds || protectedText == HeldText)
        {
            await answer.Task.WaitAsync(cancellation);
        }

        return protectedText == FailedText
            ? TranslationResult.Failure(EngineErrorCategory.BadResponse)
            : TranslationResult.Success("EN:" + protectedText);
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

internal sealed class HeldDownload : HttpMessageHandler
{
    private const int Size = 2000;

    private readonly TaskCompletionSource rest = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static DownloadManager ManagerFor(HttpMessageHandler handler, StateDatabase state, DiagnosticsLog diagnostics)
    {
        var constructor = typeof(DownloadManager)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single();
        Func<string, long?> freeSpace = _ => null;
        return (DownloadManager)constructor.Invoke([state, diagnostics, TimeProvider.System, handler, freeSpace, null]);
    }

    public void Finish() => rest.TrySetResult();

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var content = new StreamContent(new HalfThenHeld(rest.Task));
        content.Headers.ContentLength = Size;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }

    private sealed class HalfThenHeld(Task rest) : Stream
    {
        private int sent;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent == Size / 2)
            {
                await rest.WaitAsync(cancellationToken);
            }

            var count = Math.Min(buffer.Length, (sent < Size / 2 ? Size / 2 : Size) - sent);
            sent += count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
