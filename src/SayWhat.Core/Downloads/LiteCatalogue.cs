using SayWhat.Core.Diagnostics;
using SayWhat.Core.Models;

namespace SayWhat.Core.Downloads;

public sealed class LiteCatalogue(ILiteModelCatalogue publisher, DiagnosticsLog diagnostics, TimeProvider? clock = null)
    : ILiteModelCatalogue
{
    private const string Component = "Download Manager";

    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private readonly Dictionary<LanguagePair, Task<long?>> answers = new();
    private readonly Dictionary<LanguagePair, DateTimeOffset> failures = new();
    private readonly object gate = new();

    public Task<long?> FindSizeAsync(LanguagePair pair, CancellationToken cancellation)
    {
        Task<long?>? answer;
        lock (gate)
        {
            if (!answers.TryGetValue(pair, out answer) || MayAskAgain(pair))
            {
                failures.Remove(pair);
                answer = Task.Run(() => AskAsync(pair), CancellationToken.None);
                answers[pair] = answer;
            }
        }

        return answer.WaitAsync(cancellation);
    }

    private bool MayAskAgain(LanguagePair pair) =>
        failures.TryGetValue(pair, out var failed) && clock.GetUtcNow() >= failed + DownloadManager.RetryInterval;

    private async Task<long?> AskAsync(LanguagePair pair)
    {
        try
        {
            return await publisher.FindSizeAsync(pair, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                failures[pair] = clock.GetUtcNow();
            }

            diagnostics.RecordError(Component, exception.GetType().Name, $"{ModelItem.LitePairId(pair)}: catalogue check");
            throw;
        }
    }
}
