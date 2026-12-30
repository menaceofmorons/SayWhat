namespace SayWhat.Tests;

internal static class SdeTestCache
{
    private const string FetchVariable = "SAYWHAT_FETCH_TEST_SDE";
    private const string SourceUrl = "https://sde.evetech.net/tranquility/latest/{0}.jsonl";

    private static readonly string[] Tables = ["_sde", "groups", "types", "mapSolarSystems", "translationLanguages"];
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly SemaphoreSlim Filling = new(1, 1);

    public static string Root { get; } = Path.Combine(RepoPaths.SrcDirectory, "SayWhat.Tests", ".sde-cache");

    public static Task<string?> TryGetAsync() =>
        TryGetAsync(Root, url => Client.GetStreamAsync(url), Environment.GetEnvironmentVariable(FetchVariable) == "1");

    public static async Task<string?> TryGetAsync(string root, Func<string, Task<Stream>> open, bool mayFetch)
    {
        if (Tables.All(table => File.Exists(PathFor(root, table))))
        {
            return root;
        }

        if (!mayFetch)
        {
            return null;
        }

        await Filling.WaitAsync();
        try
        {
            Directory.CreateDirectory(root);
            foreach (var table in Tables.Where(table => !File.Exists(PathFor(root, table))))
            {
                var partial = PathFor(root, table) + ".partial";
                await using (var source = await open(string.Format(SourceUrl, table)))
                await using (var target = File.Create(partial))
                {
                    await source.CopyToAsync(target);
                }

                File.Move(partial, PathFor(root, table), overwrite: true);
            }
        }
        finally
        {
            Filling.Release();
        }

        return root;
    }

    private static string PathFor(string root, string table) => Path.Combine(root, table + ".jsonl");
}

public sealed class SdeTestCacheTests
{
    private const int Callers = 4;
    private const int TableCount = 5;

    private static readonly TimeSpan CopyTime = TimeSpan.FromMilliseconds(200);

    [Fact]
    public async Task Parallel_callers_fill_an_empty_cache_once()
    {
        var root = Directory.CreateTempSubdirectory("saywhat-sde-cache-").FullName;
        var requests = 0;
        Task<Stream> Open(string url)
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult<Stream>(new SlowStream());
        }

        try
        {
            var callers = Enumerable.Range(0, Callers)
                .Select(_ => Task.Run(() => SdeTestCache.TryGetAsync(root, Open, mayFetch: true), TestContext.Current.CancellationToken));

            var results = await Task.WhenAll(callers);

            Assert.All(results, result => Assert.Equal(root, result));
            Assert.Equal(TableCount, requests);
            Assert.Equal(TableCount, Directory.GetFiles(root, "*.jsonl").Length);
            Assert.Empty(Directory.GetFiles(root, "*.partial"));
        }
        finally
        {
            await TemporaryDirectory.DeleteAsync(root);
        }
    }

    private sealed class SlowStream : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await Task.Delay(CopyTime, cancellationToken);
            await destination.WriteAsync(new byte[] { 1 }, cancellationToken);
        }
    }
}
