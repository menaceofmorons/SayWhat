using System.Text.Json;
using SayWhat.Core.Downloads;
using SayWhat.Core.Models;

namespace SayWhat.Engines.Lite;

public sealed class LitePairDownloader(
    DownloadManager downloads,
    LiteCatalogue catalogue,
    ModelFolder folder,
    ModelInventory inventory)
{
    private const string FileUrl = "https://huggingface.co/Xenova/opus-mt-{0}-{1}/resolve/main/{2}";

    private readonly Dictionary<LanguagePair, Task<DownloadResult?>> running = new();
    private readonly object gate = new();

    public DateTimeOffset? RetryAt(LanguagePair pair) => downloads.RetryAt(ModelItem.LitePairId(pair));

    public Task<DownloadResult?> DownloadAsync(
        LanguagePair pair,
        Func<CancellationToken, Task<bool>> loadCheck,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(loadCheck);
        Task<DownloadResult?>? download;
        lock (gate)
        {
            if (!running.TryGetValue(pair, out download))
            {
                download = Task.Run(() => RunAsync(pair, loadCheck), CancellationToken.None);
                running[pair] = download;
            }
        }

        return download.WaitAsync(cancellation);
    }

    private async Task<DownloadResult?> RunAsync(LanguagePair pair, Func<CancellationToken, Task<bool>> loadCheck)
    {
        try
        {
            return await FetchAsync(pair, loadCheck).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                running.Remove(pair);
            }
        }
    }

    private async Task<DownloadResult?> FetchAsync(LanguagePair pair, Func<CancellationToken, Task<bool>> loadCheck)
    {
        var itemId = ModelItem.LitePairId(pair);
        if (folder.IsComplete(pair))
        {
            if (inventory.Find(itemId) is null)
            {
                inventory.AddLitePair(pair);
            }

            return new DownloadResult(itemId);
        }

        long? size;
        try
        {
            size = await catalogue.FindSizeAsync(pair, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return new DownloadResult(itemId, DownloadFailureCause.Network, $"catalogue check: {exception.GetType().Name}");
        }

        if (size is null)
        {
            return null;
        }

        var directory = folder.PathFor(pair);
        var files = LiteEngine.RequiredFiles.Select(file => new DownloadFile(
            new Uri(string.Format(FileUrl, Uri.EscapeDataString(pair.Source), Uri.EscapeDataString(pair.Target), file)),
            Path.Combine(directory, file))).ToArray();
        var result = await downloads.DownloadAsync(new DownloadRequest(itemId, files, loadCheck, size)).ConfigureAwait(false);
        if (result.Succeeded)
        {
            inventory.AddLitePair(pair);
        }

        return result;
    }
}
