using SayWhat.Core.Diagnostics;
using SayWhat.Core.Models;

namespace SayWhat.Tests;

public class ModelHostTests
{
    private const long Mb = 1024 * 1024;

    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan span) => now += span;
    }

    private sealed class FakeSession(Action? onDispose = null) : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            onDispose?.Invoke();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public FakeClock Clock { get; } = new();

        public ModelHost Host { get; }

        public Dictionary<string, int> LoadCounts { get; } = new();

        public Dictionary<string, FakeSession> Sessions { get; } = new();

        private long memoryInUse;

        public Fixture(long ceilingMb = 500, DiagnosticsLog? diagnostics = null)
        {
            Host = new ModelHost(
                TimeSpan.FromMinutes(10), ceilingMb * Mb, Clock, diagnostics, () => Interlocked.Read(ref memoryInUse));
        }

        public void Register(
            string key, long sizeMb, TaskCompletionSource? gate = null, long? realMb = null, Action? onDispose = null)
        {
            var realBytes = (realMb ?? sizeMb) * Mb;
            Host.Register(key, sizeMb * Mb, sizeMb * Mb, async _ =>
            {
                lock (LoadCounts)
                {
                    LoadCounts[key] = LoadCounts.GetValueOrDefault(key) + 1;
                }

                if (gate is not null)
                {
                    await gate.Task;
                }

                Interlocked.Add(ref memoryInUse, realBytes);
                var session = new FakeSession(() =>
                {
                    onDispose?.Invoke();
                    Interlocked.Add(ref memoryInUse, -realBytes);
                });
                lock (Sessions)
                {
                    Sessions[key] = session;
                }

                return new LoadedModel(session);
            });
        }

        public async Task UseAsync(string key)
        {
            using var lease = await Host.AcquireAsync(key, CancellationToken.None);
            Clock.Advance(TimeSpan.FromSeconds(1));
        }

        public void Dispose() => Host.Dispose();
    }

    [Fact]
    public async Task Idle_model_unloads_after_the_timeout()
    {
        using var f = new Fixture();
        f.Register("a", 100);
        await f.UseAsync("a");

        f.Clock.Advance(TimeSpan.FromMinutes(9));
        f.Host.UnloadIdle();
        Assert.Contains("a", f.Host.LoadedKeys);

        f.Clock.Advance(TimeSpan.FromMinutes(2));
        f.Host.UnloadIdle();
        Assert.Empty(f.Host.LoadedKeys);
        Assert.True(f.Sessions["a"].Disposed);
    }

    [Fact]
    public async Task Model_in_use_is_not_unloaded_when_idle_time_passes()
    {
        using var f = new Fixture();
        f.Register("a", 100);
        using var lease = await f.Host.AcquireAsync("a", CancellationToken.None);

        f.Clock.Advance(TimeSpan.FromHours(1));
        f.Host.UnloadIdle();

        Assert.Contains("a", f.Host.LoadedKeys);
    }

    [Fact]
    public async Task Least_recently_used_model_is_evicted_first()
    {
        using var f = new Fixture(300);
        f.Register("a", 100);
        f.Register("b", 100);
        f.Register("c", 100);
        f.Register("d", 100);
        await f.UseAsync("a");
        await f.UseAsync("b");
        await f.UseAsync("c");
        await f.UseAsync("a");

        await f.UseAsync("d");

        Assert.DoesNotContain("b", f.Host.LoadedKeys);
        Assert.Contains("a", f.Host.LoadedKeys);
        Assert.Contains("c", f.Host.LoadedKeys);
        Assert.Contains("d", f.Host.LoadedKeys);
        Assert.True(f.Sessions["b"].Disposed);
        Assert.False(f.Sessions["a"].Disposed);
    }

    [Fact]
    public async Task Model_in_use_is_not_evicted()
    {
        using var f = new Fixture(200);
        f.Register("a", 100);
        f.Register("b", 100);
        f.Register("c", 100);
        using var held = await f.Host.AcquireAsync("a", CancellationToken.None);
        await f.UseAsync("b");

        await f.UseAsync("c");

        Assert.Contains("a", f.Host.LoadedKeys);
        Assert.DoesNotContain("b", f.Host.LoadedKeys);
        Assert.Contains("c", f.Host.LoadedKeys);
    }

    [Fact]
    public async Task Models_in_a_pivot_chain_are_not_evicted()
    {
        using var f = new Fixture(200);
        f.Register("xx-en", 100);
        f.Register("en-yy", 100);
        f.Register("other", 100);
        using var chain = await f.Host.AcquireChainAsync(["xx-en", "en-yy"], CancellationToken.None);

        await f.UseAsync("other");

        Assert.Contains("xx-en", f.Host.LoadedKeys);
        Assert.Contains("en-yy", f.Host.LoadedKeys);
        Assert.Equal(2, chain.Leases.Count);
    }

    [Fact]
    public async Task Model_larger_than_the_ceiling_loads_after_evicting_all_else()
    {
        using var f = new Fixture(300);
        f.Register("a", 100);
        f.Register("b", 100);
        f.Register("huge", 800);
        await f.UseAsync("a");
        await f.UseAsync("b");

        await f.UseAsync("huge");

        Assert.Equal(["huge"], f.Host.LoadedKeys);
        Assert.True(f.Sessions["a"].Disposed);
        Assert.True(f.Sessions["b"].Disposed);
    }

    [Fact]
    public async Task Concurrent_requests_for_one_model_load_it_once()
    {
        using var f = new Fixture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("a", 100, gate);

        var first = f.Host.AcquireAsync("a", CancellationToken.None);
        var second = f.Host.AcquireAsync("a", CancellationToken.None);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);

        gate.SetResult();
        using var leaseOne = await first;
        using var leaseTwo = await second;

        Assert.Equal(1, f.LoadCounts["a"]);
        Assert.Same(leaseOne.Session, leaseTwo.Session);
    }

    [Fact]
    public async Task Failed_load_reaches_the_caller_and_allows_a_retry()
    {
        using var f = new Fixture();
        var attempts = 0;
        f.Host.Register("a", 10 * Mb, 10 * Mb, _ =>
            ++attempts == 1
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(new LoadedModel(new object())));

        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Host.AcquireAsync("a", CancellationToken.None));
        Assert.Empty(f.Host.LoadedKeys);

        using var lease = await f.Host.AcquireAsync("a", CancellationToken.None);
        Assert.Contains("a", f.Host.LoadedKeys);
    }

    [Fact]
    public async Task Unregistered_model_is_rejected()
    {
        using var f = new Fixture();

        await Assert.ThrowsAsync<KeyNotFoundException>(() => f.Host.AcquireAsync("missing", CancellationToken.None));
    }

    [Fact]
    public async Task Blocking_loader_does_not_block_the_calling_thread()
    {
        using var f = new Fixture();
        using var release = new ManualResetEventSlim();
        f.Host.Register("a", Mb, Mb, _ =>
        {
            release.Wait();
            return Task.FromResult(new LoadedModel(new object()));
        });

        var pending = f.Host.AcquireAsync("a", CancellationToken.None);

        Assert.False(pending.IsCompleted);
        release.Set();
        using var lease = await pending;
        Assert.Contains("a", f.Host.LoadedKeys);
    }

    [Fact]
    public async Task Cancelled_waiter_releases_its_claim()
    {
        using var f = new Fixture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("a", 100, gate);
        using var cts = new CancellationTokenSource();

        var waiting = f.Host.AcquireAsync("a", cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        gate.SetResult();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        f.Clock.Advance(TimeSpan.FromHours(1));
        f.Host.UnloadIdle();

        Assert.Empty(f.Host.LoadedKeys);
    }

    [Fact]
    public async Task Failed_chain_pin_still_disposes_models_it_evicted()
    {
        using var f = new Fixture(150);
        f.Register("a", 100);
        f.Register("b", 100);
        await f.UseAsync("a");

        await Assert.ThrowsAsync<KeyNotFoundException>(() => f.Host.AcquireChainAsync(["b", "missing"], CancellationToken.None));

        Assert.True(f.Sessions["a"].Disposed);
    }

    [Fact]
    public async Task Throwing_session_dispose_does_not_stop_other_unloads()
    {
        using var f = new Fixture();
        f.Host.Register("bad", Mb, Mb, _ => Task.FromResult(new LoadedModel(new ThrowingSession())));
        f.Register("good", 1);
        await f.UseAsync("bad");
        await f.UseAsync("good");

        f.Clock.Advance(TimeSpan.FromHours(1));
        f.Host.UnloadIdle();

        Assert.Empty(f.Host.LoadedKeys);
        Assert.True(f.Sessions["good"].Disposed);
    }

    [Fact]
    public async Task Dispose_frees_a_session_that_finishes_loading_afterwards()
    {
        var f = new Fixture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("a", 100, gate);
        var pending = f.Host.AcquireAsync("a", CancellationToken.None);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        f.Dispose();
        gate.SetResult();

        await Eventually(() => f.Sessions.TryGetValue("a", out var session) && session.Disposed);
        try
        {
            (await pending).Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [Fact]
    public async Task Dispose_keeps_a_session_in_use_until_its_lease_is_released()
    {
        var f = new Fixture();
        f.Register("a", 100);
        var first = await f.Host.AcquireAsync("a", CancellationToken.None);
        var second = await f.Host.AcquireAsync("a", CancellationToken.None);

        f.Dispose();
        Assert.False(f.Sessions["a"].Disposed);
        first.Dispose();
        first.Dispose();
        Assert.False(f.Sessions["a"].Disposed);
        second.Dispose();

        Assert.True(f.Sessions["a"].Disposed);
    }

    [Fact]
    public async Task Acquire_after_dispose_throws()
    {
        var f = new Fixture();
        f.Register("a", 100);
        f.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Host.AcquireAsync("a", CancellationToken.None));
    }

    [Fact]
    public async Task Models_are_counted_at_measured_memory_and_evicted_to_stay_under_the_ceiling()
    {
        using var f = new Fixture(500);
        f.Register("a", 100, realMb: 300);
        f.Register("b", 100, realMb: 300);
        await f.UseAsync("a");
        Assert.Equal(300 * Mb, f.Host.LoadedBytes);

        await f.UseAsync("b");

        Assert.Equal(["b"], f.Host.LoadedKeys);
        Assert.Equal(300 * Mb, f.Host.LoadedBytes);
        Assert.True(f.Sessions["a"].Disposed);
    }

    [Fact]
    public async Task A_measured_size_is_used_to_make_room_before_the_model_loads_again()
    {
        using var f = new Fixture(500);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("big", 100, realMb: 400);
        f.Register("small", 200);
        await f.UseAsync("big");
        await f.UseAsync("small");
        Assert.Equal(["small"], f.Host.LoadedKeys);
        f.Register("big", 100, gate, realMb: 400);

        var pending = f.Host.AcquireAsync("big", CancellationToken.None);

        Assert.True(f.Sessions["small"].Disposed);
        Assert.Equal(400 * Mb, f.Host.LoadedBytes);
        gate.SetResult();
        (await pending).Dispose();
    }

    [Fact]
    public async Task A_growth_smaller_than_the_registered_size_is_not_counted()
    {
        using var f = new Fixture();
        f.Register("a", 100, realMb: 0);

        await f.UseAsync("a");

        Assert.Equal(100 * Mb, f.Host.LoadedBytes);
    }

    [Fact]
    public async Task Growth_far_beyond_the_registered_size_is_counted_only_up_to_the_bound()
    {
        using var f = new Fixture(800);
        f.Register("a", 100, realMb: 2000);
        f.Register("b", 100);
        await f.UseAsync("b");

        await f.UseAsync("a");

        Assert.Equal((600 + 100) * Mb, f.Host.LoadedBytes);
        Assert.Contains("b", f.Host.LoadedKeys);
    }

    [Fact]
    public async Task A_loaded_model_the_next_chain_needs_is_not_evicted_to_load_its_partner()
    {
        using var f = new Fixture(200);
        f.Register("en-yy", 100);
        f.Register("other", 100);
        f.Register("xx-en", 100);
        await f.UseAsync("en-yy");
        await f.UseAsync("other");

        using var chain = await f.Host.AcquireChainAsync(["xx-en", "en-yy"], CancellationToken.None);

        Assert.Equal(1, f.LoadCounts["en-yy"]);
        Assert.Equal(["en-yy", "xx-en"], f.Host.LoadedKeys.Order().ToArray());
    }

    [Fact]
    public async Task A_pivot_larger_than_the_ceiling_loads_once_all_else_is_evicted()
    {
        using var f = new Fixture(300);
        f.Register("other", 100);
        f.Register("xx-en", 100, realMb: 250);
        f.Register("en-yy", 100, realMb: 250);
        await f.UseAsync("other");

        using var chain = await f.Host.AcquireChainAsync(["xx-en", "en-yy"], CancellationToken.None);

        Assert.Equal(["en-yy", "xx-en"], f.Host.LoadedKeys.Order().ToArray());
        Assert.Equal(500 * Mb, f.Host.LoadedBytes);
        Assert.True(f.Sessions["other"].Disposed);
        Assert.False(f.Sessions["xx-en"].Disposed);
        Assert.False(f.Sessions["en-yy"].Disposed);
    }

    [Fact]
    public async Task Load_in_progress_is_reported()
    {
        using var f = new Fixture();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("a", 100, gate);
        Assert.False(f.Host.IsLoading("a"));

        var pending = f.Host.AcquireAsync("a", CancellationToken.None);
        Assert.True(f.Host.IsLoading("a"));

        gate.SetResult();
        using var lease = await pending;
        Assert.False(f.Host.IsLoading("a"));
    }

    [Fact]
    public async Task Unload_all_frees_idle_models_and_skips_those_in_use()
    {
        using var f = new Fixture();
        f.Register("idle", 100);
        f.Register("used", 100);
        await f.UseAsync("idle");
        var lease = await f.Host.AcquireAsync("used", CancellationToken.None);

        f.Host.UnloadAll();

        Assert.Equal(["used"], f.Host.LoadedKeys);
        Assert.True(f.Sessions["idle"].Disposed);
        Assert.False(f.Sessions["used"].Disposed);
        lease.Dispose();
        f.Host.UnloadAll();
        Assert.True(f.Sessions["used"].Disposed);
    }

    [Fact]
    public async Task Dispose_and_load_errors_are_recorded_and_do_not_stop_other_unloads()
    {
        var folder = Path.Combine(Path.GetTempPath(), "saywhat-host-" + Guid.NewGuid().ToString("N"));
        var diagnostics = new DiagnosticsLog(folder, TimeSpan.FromDays(1));
        using var f = new Fixture(diagnostics: diagnostics);
        f.Host.Register("bad", Mb, Mb, _ => Task.FromResult(new LoadedModel(new ThrowingSession())));
        f.Host.Register("broken", Mb, Mb, _ => throw new IOException("cannot load"));
        f.Register("good", 1);
        await f.UseAsync("bad");
        await f.UseAsync("good");
        await Assert.ThrowsAsync<IOException>(() => f.Host.AcquireAsync("broken", CancellationToken.None));

        f.Host.UnloadAll();
        diagnostics.Flush();

        var written = await File.ReadAllTextAsync(diagnostics.FilePath, TestContext.Current.CancellationToken);
        Assert.Contains("Model Host: InvalidOperationException: bad: dispose", written);
        Assert.Contains("Model Host: IOException: broken: load", written);
        Assert.True(f.Sessions["good"].Disposed);
        await TemporaryDirectory.DeleteAsync(folder);
    }

    [Fact]
    public async Task Queued_loads_whose_requests_expire_are_dropped()
    {
        using var f = new Fixture(500);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("running", 100, gate);
        using var expiry = new CancellationTokenSource();
        var running = f.Host.AcquireAsync("running", expiry.Token);
        await Eventually(() => f.LoadCounts.ContainsKey("running"));

        var queued = new List<Task<ModelLease>>();
        foreach (var key in new[] { "b", "c", "d" })
        {
            f.Register(key, 100);
            queued.Add(f.Host.AcquireAsync(key, expiry.Token));
        }

        await expiry.CancelAsync();
        foreach (var waiting in queued.Prepend(running))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        Assert.Equal(["running"], f.Host.LoadedKeys);
        Assert.Equal(100 * Mb, f.Host.LoadedBytes);
        gate.SetResult();
        await f.Host.RunBetweenLoadsAsync(() => { }, TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(["running"], f.LoadCounts.Keys);
    }

    [Fact]
    public async Task A_queued_load_another_request_still_waits_for_is_kept()
    {
        using var f = new Fixture(500);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("running", 100, gate);
        f.Register("b", 100);
        var running = f.Host.AcquireAsync("running", CancellationToken.None);
        await Eventually(() => f.LoadCounts.ContainsKey("running"));
        using var expiry = new CancellationTokenSource();
        var expiring = f.Host.AcquireAsync("b", expiry.Token);
        var waiting = f.Host.AcquireAsync("b", CancellationToken.None);

        await expiry.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => expiring);
        gate.SetResult();
        using var first = await running;
        using var second = await waiting;

        Assert.Equal(1, f.LoadCounts["b"]);
        Assert.Contains("b", f.Host.LoadedKeys);
    }

    [Fact]
    public async Task A_load_nobody_waits_for_is_evicted_when_it_finishes_over_the_ceiling()
    {
        using var f = new Fixture(150);
        var abandonedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wantedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("abandoned", 100, abandonedGate);
        f.Register("wanted", 100, wantedGate);
        using var expiry = new CancellationTokenSource();
        var abandoned = f.Host.AcquireAsync("abandoned", expiry.Token);
        await Eventually(() => f.LoadCounts.ContainsKey("abandoned"));
        await expiry.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        var wanted = f.Host.AcquireAsync("wanted", CancellationToken.None);

        abandonedGate.SetResult();
        await Eventually(() => f.LoadCounts.ContainsKey("wanted"));

        Assert.True(f.Sessions["abandoned"].Disposed);
        Assert.Equal(["wanted"], f.Host.LoadedKeys);
        wantedGate.SetResult();
        (await wanted).Dispose();
    }

    [Fact]
    public async Task A_measured_model_keeps_its_measured_size_over_the_unmeasured_estimate()
    {
        using var f = new Fixture(500);
        f.Host.Register("a", 100 * Mb, 300 * Mb, _ => Task.FromResult(new LoadedModel(new object())));
        var pending = f.Host.AcquireAsync("a", CancellationToken.None);
        (await pending).Dispose();
        Assert.Equal(100 * Mb, f.Host.LoadedBytes);
        f.Host.UnloadAll();

        var gate = new TaskCompletionSource<LoadedModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Host.Register("a", 100 * Mb, 300 * Mb, _ => gate.Task);
        var again = f.Host.AcquireAsync("a", CancellationToken.None);

        Assert.Equal(100 * Mb, f.Host.LoadedBytes);
        gate.SetResult(new LoadedModel(new object()));
        (await again).Dispose();
    }

    [Fact]
    public async Task A_load_waits_until_an_evicted_model_still_finishing_its_load_is_freed()
    {
        using var victimDisposing = new ManualResetEventSlim();
        using var victimRelease = new ManualResetEventSlim();
        using var abandonedDisposing = new ManualResetEventSlim();
        using var abandonedRelease = new ManualResetEventSlim();
        using var f = new Fixture(500);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Register("victim", 200, onDispose: () =>
        {
            victimDisposing.Set();
            victimRelease.Wait();
        });
        f.Register("abandoned", 100, gate, realMb: 400, onDispose: () =>
        {
            abandonedDisposing.Set();
            abandonedRelease.Wait();
        });
        f.Register("next", 200, realMb: 300);

        try
        {
            await f.UseAsync("victim");
            using var expiry = new CancellationTokenSource();
            var abandoned = f.Host.AcquireAsync("abandoned", expiry.Token);
            await Eventually(() => f.LoadCounts.ContainsKey("abandoned"));
            await expiry.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            gate.SetResult();
            await Eventually(() => victimDisposing.IsSet);

            var next = f.Host.AcquireAsync("next", CancellationToken.None);
            Assert.Equal(["next"], f.Host.LoadedKeys);
            victimRelease.Set();
            await Eventually(() => abandonedDisposing.IsSet);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            var loadedEarly = f.LoadCounts.ContainsKey("next");
            abandonedRelease.Set();
            (await next).Dispose();

            Assert.False(loadedEarly);
            Assert.Equal(300 * Mb, f.Host.LoadedBytes);
        }
        finally
        {
            victimRelease.Set();
            abandonedRelease.Set();
        }
    }

    private sealed class ThrowingSession : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("dispose failed");
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 3000 && !condition(); attempt++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition());
    }
}
