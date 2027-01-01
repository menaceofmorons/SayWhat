using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SayWhat.Core.Downloads;
using SayWhat.Core.Engines;
using SayWhat.Core.Models;

namespace SayWhat.Engines.Lite;

public sealed partial class LiteEngine : IEngine
{
    public const string SourceTokeniserFile = "source.spm";
    public const string TargetTokeniserFile = "target.spm";
    public const string VocabularyFile = "vocab.json";
    public const string EncoderFile = "onnx/encoder_model_quantized.onnx";
    public const string DecoderFile = "onnx/decoder_model_merged_quantized.onnx";
    public const int MaxParallelRequests = 1;
    public const string WarmUpLine = "Hello.";

    private const string Pivot = "en";
    private const string Component = "Lite";

    // TUNE: Lite pairs load at about 3 times their file size (305-370 MB from 105-112 MB of files).
    private const int UnmeasuredBytesPerFileByte = 3;

    public static IReadOnlyList<string> RequiredFiles { get; } =
        [SourceTokeniserFile, TargetTokeniserFile, VocabularyFile, EncoderFile, DecoderFile];

    private readonly ModelFolder folder;
    private readonly ILiteModelCatalogue catalogue;
    private readonly Func<ModelHost> hostFactory;
    private readonly Func<string, ILitePairTranslator> loader;
    private readonly TimeSpan requestTimeout;
    private readonly LiteModelSupport? support;
    private readonly object gate = new();
    private ModelHost? host;
    private int releases;

    public LiteEngine(
        ModelFolder folder,
        ILiteModelCatalogue catalogue,
        Func<ModelHost> hostFactory,
        Func<string, ILitePairTranslator> loader,
        TimeSpan requestTimeout,
        LiteModelSupport? support = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(hostFactory);
        ArgumentNullException.ThrowIfNull(loader);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requestTimeout, TimeSpan.Zero);
        this.folder = folder;
        this.catalogue = catalogue;
        this.hostFactory = hostFactory;
        this.loader = loader;
        this.requestTimeout = requestTimeout;
        this.support = support;
    }

    public EngineDescription Describe() =>
        new("Lite", EngineLocality.Local, "characters", false, MaxParallelRequests);

    public async Task<PrepareResult> Prepare(string sourceLanguage, string targetLanguage, CancellationToken cancellation)
    {
        try
        {
            var route = await ResolveRoute(sourceLanguage, targetLanguage, cancellation).ConfigureAwait(false);
            if (route is null)
            {
                return new PrepareResult.NoModel();
            }

            var missing = route.Where(leg => !leg.OnDisk).ToList();
            if (missing.Count == 0)
            {
                return new PrepareResult.Ready();
            }

            var size = missing.Sum(leg => leg.DownloadBytes);
            if (support is null)
            {
                return new PrepareResult.NeedsDownload(size);
            }

            var retryAt = missing.Select(leg => support.Downloader.RetryAt(leg.Pair)).Max();
            return retryAt is null
                ? new PrepareResult.NeedsDownload(size, DownloadMissing(support, missing))
                : new PrepareResult.Unavailable($"Model download failed; next attempt after {retryAt:u}");
        }
        catch (Exception exception) when (!cancellation.IsCancellationRequested)
        {
            return new PrepareResult.Unavailable(exception.Message);
        }
    }

    public async Task<TranslationResult> Translate(
        string protectedText,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(protectedText);
        var releasesAtStart = Volatile.Read(ref releases);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        request.CancelAfter(requestTimeout);
        var token = request.Token;
        try
        {
            var route = await ResolveRoute(sourceLanguage, targetLanguage, token).ConfigureAwait(false);
            if (route is null)
            {
                return TranslationResult.Failure(EngineErrorCategory.NoModel);
            }

            if (route.Any(leg => !leg.OnDisk))
            {
                return TranslationResult.Failure(EngineErrorCategory.Unavailable, "Model not downloaded");
            }

            var modelHost = CurrentHost();
            foreach (var leg in route)
            {
                var fileBytes = SizeOnDisk(folder.PathFor(leg.Pair));
                modelHost.Register(
                    KeyFor(leg.Pair),
                    fileBytes,
                    _ => Task.FromResult(new LoadedModel(LoadAndWarmUp(leg.Pair))),
                    fileBytes * UnmeasuredBytesPerFileByte);
            }

            return await TranslateOnRoute(modelHost, route, protectedText, releasesAtStart, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return TranslationResult.Failure(EngineErrorCategory.Timeout);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return TranslationResult.Failure(EngineErrorCategory.Unavailable, exception.Message);
        }
    }

    private ILitePairTranslator LoadAndWarmUp(LanguagePair pair)
    {
        var translator = loader(folder.PathFor(pair));
        try
        {
            translator.Translate(WarmUpLine, CancellationToken.None);
        }
        catch (Exception exception)
        {
            support?.Diagnostics.RecordError(Component, exception.GetType().Name, $"{ModelItem.LitePairId(pair)}: warm-up");
        }

        return translator;
    }

    public Task Release()
    {
        ModelHost? current;
        lock (gate)
        {
            releases++;
            current = host;
        }

        current?.UnloadAll();
        return Task.CompletedTask;
    }

    private async Task<TranslationResult> TranslateOnRoute(
        ModelHost modelHost,
        IReadOnlyList<Leg> route,
        string text,
        int releasesAtStart,
        CancellationToken cancellation)
    {
        ModelChain chain;
        try
        {
            var keys = route.Select(leg => KeyFor(leg.Pair)).ToArray();
            chain = await Task.Run(() => modelHost.AcquireChainAsync(keys, cancellation), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            UnloadIfReleased(modelHost, releasesAtStart);
            if (exception is OperationCanceledException)
            {
                throw;
            }

            return TranslationResult.Failure(EngineErrorCategory.Unavailable, exception.Message);
        }

        return await Task.Run(() => TranslateOnChain(modelHost, chain, route, text, releasesAtStart, cancellation), CancellationToken.None)
            .WaitAsync(cancellation)
            .ConfigureAwait(false);
    }

    private TranslationResult TranslateOnChain(
        ModelHost modelHost,
        ModelChain chain,
        IReadOnlyList<Leg> route,
        string text,
        int releasesAtStart,
        CancellationToken cancellation)
    {
        try
        {
            MarkUsed(route);
            var current = text;
            foreach (var lease in chain.Leases)
            {
                current = ((ILitePairTranslator)lease.Session).Translate(current, cancellation);
            }

            return text.Length > 0 && string.IsNullOrWhiteSpace(current)
                ? TranslationResult.Failure(EngineErrorCategory.BadResponse, "Empty translation")
                : TranslationResult.Success(current);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return TranslationResult.Failure(EngineErrorCategory.BadResponse, exception.Message);
        }
        finally
        {
            chain.Dispose();
            UnloadIfReleased(modelHost, releasesAtStart);
        }
    }

    private void UnloadIfReleased(ModelHost modelHost, int releasesAtStart)
    {
        if (releasesAtStart != Volatile.Read(ref releases))
        {
            modelHost.UnloadAll();
        }
    }

    private async Task<PrepareResult> DownloadMissing(LiteModelSupport models, IReadOnlyList<Leg> missing)
    {
        var outcomes = await Task.WhenAll(missing.Select(leg => DownloadPair(models, leg.Pair)).ToArray()).ConfigureAwait(false);
        return outcomes.FirstOrDefault(outcome => outcome is PrepareResult.NoModel)
            ?? outcomes.FirstOrDefault(outcome => outcome is PrepareResult.Unavailable)
            ?? new PrepareResult.Ready();
    }

    private async Task<PrepareResult> DownloadPair(LiteModelSupport models, LanguagePair pair)
    {
        try
        {
            var result = await models.Downloader.DownloadAsync(pair, stop => CheckLoads(pair, stop)).ConfigureAwait(false);
            if (result is null)
            {
                WriteState(pair, () => models.NoModelPairs.Record(pair));
                return new PrepareResult.NoModel();
            }

            return result.Succeeded
                ? new PrepareResult.Ready()
                : new PrepareResult.Unavailable($"{result.Failure}: {result.Detail}");
        }
        catch (Exception exception)
        {
            return new PrepareResult.Unavailable(exception.Message);
        }
    }

    private async Task<bool> CheckLoads(LanguagePair pair, CancellationToken cancellation)
    {
        await CurrentHost()
            .RunBetweenLoadsAsync(() => loader(folder.PathFor(pair)).Dispose(), cancellation)
            .ConfigureAwait(false);
        return true;
    }

    private void MarkUsed(IReadOnlyList<Leg> route)
    {
        if (support is null)
        {
            return;
        }

        foreach (var leg in route)
        {
            WriteState(leg.Pair, () =>
            {
                if (!support.Inventory.MarkUsed(ModelItem.LitePairId(leg.Pair)))
                {
                    support.Inventory.AddLitePair(leg.Pair);
                }
            });
        }
    }

    private void WriteState(LanguagePair pair, Action write)
    {
        try
        {
            write();
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            support?.Diagnostics.RecordError(Component, exception.GetType().Name, $"{ModelItem.LitePairId(pair)}: state");
        }
    }

    [GeneratedRegex("^[A-Za-z]{2,8}$")]
    private static partial Regex LanguageCode();

    private async Task<IReadOnlyList<Leg>?> ResolveRoute(string source, string target, CancellationToken cancellation)
    {
        if (source is null || target is null || !LanguageCode().IsMatch(source) || !LanguageCode().IsMatch(target))
        {
            return null;
        }

        var toPivot = new LanguagePair(source, Pivot);
        var fromPivot = new LanguagePair(Pivot, target);
        var canPivot = source != Pivot && target != Pivot && source != target;
        Leg? direct;
        try
        {
            direct = await ResolveLeg(new LanguagePair(source, target), cancellation).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellation.IsCancellationRequested
            && canPivot && folder.IsComplete(toPivot) && folder.IsComplete(fromPivot))
        {
            direct = null;
        }

        if (direct is not null)
        {
            return [direct];
        }

        if (!canPivot || IsKnownMissing(toPivot) || IsKnownMissing(fromPivot))
        {
            return null;
        }

        var first = await ResolveLeg(toPivot, cancellation).ConfigureAwait(false);
        var second = await ResolveLeg(fromPivot, cancellation).ConfigureAwait(false);
        return first is null || second is null ? null : [first, second];
    }

    private bool IsKnownMissing(LanguagePair pair) =>
        !folder.IsComplete(pair) && support is not null && support.NoModelPairs.IsSkipped(pair);

    private async Task<Leg?> ResolveLeg(LanguagePair pair, CancellationToken cancellation)
    {
        if (folder.IsComplete(pair))
        {
            return new Leg(pair, true, 0);
        }

        if (IsKnownMissing(pair))
        {
            return null;
        }

        var size = await catalogue.FindSizeAsync(pair, cancellation).ConfigureAwait(false);
        if (support is not null)
        {
            WriteState(pair, size is null ? () => support.NoModelPairs.Record(pair) : () => support.NoModelPairs.Remove(pair));
        }

        return size is null ? null : new Leg(pair, false, size.Value);
    }

    private ModelHost CurrentHost()
    {
        lock (gate)
        {
            return host ??= hostFactory();
        }
    }

    private static string KeyFor(LanguagePair pair) => $"lite/{pair.Source}-{pair.Target}";

    private static long SizeOnDisk(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);

    private sealed record Leg(LanguagePair Pair, bool OnDisk, long DownloadBytes);
}
