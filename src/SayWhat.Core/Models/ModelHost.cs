using System.Diagnostics;
using SayWhat.Core.Diagnostics;

namespace SayWhat.Core.Models;

public sealed class ModelHost : IDisposable
{
    private const string Component = "Model Host";

    // TUNE: above the largest loaded-to-file ratio of Lite pairs (250-490 MB from 100-127 MB of files), so only other allocations are cut.
    private const int MostGrowthPerFileByte = 6;

    private static readonly TimeSpan SweepPeriod = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, Registration> registrations = new();
    private readonly Dictionary<string, Entry> entries = new();
    private readonly Dictionary<string, long> measuredBytes = new();
    private readonly List<Task> evictions = new();
    private readonly SemaphoreSlim loadGate = new(1, 1);
    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly TimeSpan idleTimeout;
    private readonly long memoryCeilingBytes;
    private readonly DiagnosticsLog? diagnostics;
    private readonly Func<long> memoryInUse;
    private readonly ITimer sweepTimer;
    private bool disposed;

    public ModelHost(
        TimeSpan idleTimeout,
        long memoryCeilingBytes,
        TimeProvider clock,
        DiagnosticsLog? diagnostics = null,
        Func<long>? memoryInUse = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        this.idleTimeout = idleTimeout;
        this.memoryCeilingBytes = memoryCeilingBytes;
        this.clock = clock;
        this.diagnostics = diagnostics;
        this.memoryInUse = memoryInUse ?? PrivateBytes;
        sweepTimer = clock.CreateTimer(_ => UnloadIdle(), null, SweepPeriod, SweepPeriod);
    }

    public long LoadedBytes
    {
        get
        {
            lock (gate)
            {
                return TotalBytes();
            }
        }
    }

    public IReadOnlyCollection<string> LoadedKeys
    {
        get
        {
            lock (gate)
            {
                return entries.Keys.ToArray();
            }
        }
    }

    public void Register(
        string key,
        long fileBytes,
        long expectedBytes,
        Func<CancellationToken, Task<LoadedModel>> loader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(loader);
        lock (gate)
        {
            registrations[key] = new Registration(fileBytes, expectedBytes, loader);
        }
    }

    public bool IsLoading(string key)
    {
        lock (gate)
        {
            return entries.TryGetValue(key, out var entry) && !entry.Loading.IsCompleted;
        }
    }

    public async Task<ModelLease> AcquireAsync(string key, CancellationToken cancellation)
    {
        var chain = await AcquireChainAsync([key], cancellation).ConfigureAwait(false);
        return chain.Leases[0];
    }

    public async Task<ModelChain> AcquireChainAsync(IReadOnlyList<string> keys, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var pinned = new Entry?[keys.Count];
        var toUnload = new List<Entry>();
        try
        {
            try
            {
                lock (gate)
                {
                    ObjectDisposedException.ThrowIf(disposed, this);
                    for (var index = 0; index < keys.Count; index++)
                    {
                        pinned[index] = entries.TryGetValue(keys[index], out var loaded) ? Claim(loaded) : null;
                    }

                    for (var index = 0; index < keys.Count; index++)
                    {
                        pinned[index] ??= Pin(keys[index], toUnload);
                    }
                }
            }
            finally
            {
                DisposeAll(toUnload);
            }

            var leases = new List<ModelLease>();
            foreach (var entry in pinned.OfType<Entry>())
            {
                var model = await entry.Loading.WaitAsync(cancellation).ConfigureAwait(false);
                leases.Add(new ModelLease(this, entry, model.Session));
            }

            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
            }

            return new ModelChain(leases);
        }
        catch
        {
            foreach (var entry in pinned.OfType<Entry>())
            {
                Unpin(entry);
            }

            throw;
        }
    }

    public async Task RunBetweenLoadsAsync(Action work, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(work);
        await loadGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            work();
        }
        finally
        {
            loadGate.Release();
        }
    }

    public void UnloadIdle()
    {
        var toUnload = new List<Entry>();
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var entry in entries.Values.ToArray())
            {
                if (entry.Pins == 0 && entry.Loading.IsCompletedSuccessfully && now - entry.LastUsed >= idleTimeout)
                {
                    entries.Remove(entry.Key);
                    toUnload.Add(entry);
                }
            }
        }

        DisposeAll(toUnload);
    }

    public void UnloadAll()
    {
        var toUnload = new List<Entry>();
        lock (gate)
        {
            foreach (var entry in entries.Values.Where(entry => entry.Pins == 0).ToArray())
            {
                entries.Remove(entry.Key);
                toUnload.Add(entry);
            }
        }

        DisposeAll(toUnload);
    }

    public void Dispose()
    {
        sweepTimer.Dispose();
        List<Entry> idle;
        lock (gate)
        {
            disposed = true;
            idle = entries.Values.Where(entry => entry.Pins == 0).ToList();
            entries.Clear();
        }

        DisposeAll(idle);
    }

    internal void Release(Entry entry) => Unpin(entry);

    private Entry Claim(Entry entry)
    {
        entry.Pins++;
        entry.LastUsed = clock.GetUtcNow();
        return entry;
    }

    private Entry Pin(string key, List<Entry> toUnload)
    {
        if (entries.TryGetValue(key, out var existing))
        {
            return Claim(existing);
        }

        if (!registrations.TryGetValue(key, out var registration))
        {
            throw new KeyNotFoundException($"No model registered for '{key}'.");
        }

        var measured = measuredBytes.TryGetValue(key, out var previousBytes);
        var leastBytes = Math.Max(registration.FileBytes, previousBytes);
        var incomingBytes = measured ? leastBytes : Math.Max(leastBytes, registration.ExpectedBytes);
        EvictLeastRecentlyUsed(incomingBytes, toUnload);
        var entry = new Entry(key, incomingBytes, leastBytes, clock.GetUtcNow()) { Pins = 1 };
        entries[key] = entry;
        entry.Loading = Task.Run(() => LoadAsync(entry, registration));
        return entry;
    }

    private long TotalBytes() => entries.Values.Sum(entry => entry.Bytes);

    private void EvictLeastRecentlyUsed(long incomingBytes, List<Entry> toUnload)
    {
        var candidates = entries.Values
            .Where(entry => entry.Pins == 0 && entry.Loaded)
            .OrderBy(entry => entry.LastUsed)
            .ToList();
        var total = TotalBytes();
        foreach (var candidate in candidates)
        {
            if (total + incomingBytes <= memoryCeilingBytes)
            {
                break;
            }

            entries.Remove(candidate.Key);
            toUnload.Add(candidate);
            evictions.Add(candidate.Freed.Task);
            total -= candidate.Bytes;
        }
    }

    private Task EvictedModelsFreed()
    {
        lock (gate)
        {
            evictions.RemoveAll(eviction => eviction.IsCompleted);
            return Task.WhenAll(evictions);
        }
    }

    private async Task<LoadedModel> LoadAsync(Entry entry, Registration registration)
    {
        await loadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await EvictedModelsFreed().ConfigureAwait(false);
            Start(entry);
            var before = memoryInUse();
            var model = await registration.Loader(CancellationToken.None).ConfigureAwait(false);
            CountLoaded(entry, model, memoryInUse() - before, registration.FileBytes);
            return model;
        }
        catch (Exception exception) when (!entry.Dropped)
        {
            lock (gate)
            {
                if (IsCurrent(entry))
                {
                    entries.Remove(entry.Key);
                }
            }

            diagnostics?.RecordError(Component, exception.GetType().Name, $"{entry.Key}: load");
            throw;
        }
        finally
        {
            loadGate.Release();
        }
    }

    private void Start(Entry entry)
    {
        lock (gate)
        {
            if (entry.Dropped)
            {
                throw new OperationCanceledException();
            }

            entry.Started = true;
        }
    }

    private bool IsCurrent(Entry entry) =>
        entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry);

    private void CountLoaded(Entry entry, LoadedModel model, long growthBytes, long fileBytes)
    {
        var mostBytes = fileBytes > 0 ? fileBytes * MostGrowthPerFileByte : long.MaxValue;
        var toUnload = new List<Entry>();
        lock (gate)
        {
            entry.Bytes = Math.Max(entry.LeastBytes, Math.Min(growthBytes, mostBytes));
            measuredBytes[entry.Key] = entry.Bytes;
            entry.Loaded = true;
            if (IsCurrent(entry))
            {
                EvictLeastRecentlyUsed(0, toUnload);
            }
        }

        if (toUnload.Remove(entry))
        {
            DisposeSession(entry, Task.FromResult(model));
        }

        DisposeAll(toUnload);
    }

    private static long PrivateBytes()
    {
        using var process = Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    private void Unpin(Entry entry)
    {
        bool orphaned;
        lock (gate)
        {
            entry.Pins--;
            entry.LastUsed = clock.GetUtcNow();
            if (entry.Pins == 0 && !entry.Started)
            {
                entry.Dropped = true;
                if (IsCurrent(entry))
                {
                    entries.Remove(entry.Key);
                }
            }

            orphaned = disposed && entry.Pins == 0;
        }

        if (orphaned)
        {
            DisposeAll([entry]);
        }
    }

    private void DisposeAll(List<Entry> unloaded)
    {
        foreach (var entry in unloaded)
        {
            if (entry.Loading.IsCompleted)
            {
                DisposeSession(entry, entry.Loading);
            }
            else
            {
                entry.Loading.ContinueWith(
                    loading => DisposeSession(entry, loading),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }
        }
    }

    private void DisposeSession(Entry entry, Task<LoadedModel> loading)
    {
        try
        {
            if (loading.IsCompletedSuccessfully && loading.Result.Session is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
        catch (Exception exception)
        {
            diagnostics?.RecordError(Component, exception.GetType().Name, $"{entry.Key}: dispose");
        }
        finally
        {
            entry.Freed.TrySetResult();
        }
    }

    private sealed record Registration(long FileBytes, long ExpectedBytes, Func<CancellationToken, Task<LoadedModel>> Loader);

    internal sealed class Entry(string key, long bytes, long leastBytes, DateTimeOffset lastUsed)
    {
        public string Key { get; } = key;

        public long Bytes { get; set; } = bytes;

        public long LeastBytes { get; } = leastBytes;

        public DateTimeOffset LastUsed { get; set; } = lastUsed;

        public bool Started { get; set; }

        public bool Dropped { get; set; }

        public bool Loaded { get; set; }

        public int Pins { get; set; }

        public Task<LoadedModel> Loading { get; set; } = null!;

        public TaskCompletionSource Freed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed class ModelLease : IDisposable
{
    private readonly ModelHost host;
    private readonly ModelHost.Entry entry;
    private int released;

    internal ModelLease(ModelHost host, ModelHost.Entry entry, object session)
    {
        this.host = host;
        this.entry = entry;
        Session = session;
    }

    public object Session { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref released, 1) == 0)
        {
            host.Release(entry);
        }
    }
}

public sealed class ModelChain(IReadOnlyList<ModelLease> leases) : IDisposable
{
    public IReadOnlyList<ModelLease> Leases { get; } = leases;

    public void Dispose()
    {
        foreach (var lease in Leases)
        {
            lease.Dispose();
        }
    }
}
