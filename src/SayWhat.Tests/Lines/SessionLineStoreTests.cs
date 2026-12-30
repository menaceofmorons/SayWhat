using SayWhat.Core.Lines;
using SayWhat.Core.LogIngest;

namespace SayWhat.Tests.Lines;

public class SessionLineStoreTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task AddKeepsArrivalOrderAndRaisesOneEvent()
    {
        var store = new SessionLineStore();
        var changes = new List<LineChange>();
        store.Changed += changes.Add;

        Assert.True(store.Add(LineTestData.Make(3)));
        Assert.True(store.Add(LineTestData.Make(1)));
        await Delivered(store);

        Assert.Equal([3, 1], store.Snapshot().Select(l => l.LineId.Sequence));
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal(LineChangeKind.Added, c.Kind));
    }

    [Fact]
    public async Task DuplicateAddIsRefusedWithoutEvent()
    {
        var store = new SessionLineStore();
        store.Add(LineTestData.Make(1));
        var raised = 0;
        store.Changed += _ => raised++;

        Assert.False(store.Add(LineTestData.Make(1)));
        await Delivered(store);
        Assert.Equal(0, raised);
        Assert.Equal(1, store.Count);
    }

    [Fact]
    public async Task UpdateByLineIdKeepsDisplayOrder()
    {
        var store = new SessionLineStore();
        var changes = new List<LineChange>();
        store.Add(LineTestData.Make(1));
        store.Add(LineTestData.Make(2));
        store.Add(LineTestData.Make(3));
        store.Changed += changes.Add;

        var result = store.Update(
            LineTestData.Make(1).LineId,
            l => l with { State = LineState.Translated, TranslatedText = "hello" });
        await Delivered(store);

        Assert.Equal(LineUpdateResult.Applied, result);
        Assert.Equal([1, 2, 3], store.Snapshot().Select(l => l.LineId.Sequence));
        Assert.Equal("hello", store.Snapshot()[0].TranslatedText);
        var change = Assert.Single(changes);
        Assert.Equal(LineChangeKind.Updated, change.Kind);
        Assert.True(store.TryGet(change.Line.LineId, out var stored));
        Assert.Equal(LineState.Translated, stored.State);
    }

    [Fact]
    public void UnknownLineIdIsNotFound()
    {
        var store = new SessionLineStore();
        Assert.Equal(LineUpdateResult.NotFound, store.Update(new LineId(9, 9), l => l));
        Assert.False(store.TryGet(new LineId(9, 9), out _));
    }

    [Theory]
    [InlineData(LineState.PassThrough)]
    [InlineData(LineState.PassThroughTranslationOff)]
    [InlineData(LineState.LanguageUnknown)]
    [InlineData(LineState.SameLanguage)]
    [InlineData(LineState.Translated)]
    public async Task UpdateToFinalLineIsRefused(LineState state)
    {
        var store = new SessionLineStore();
        var line = LineTestData.Make(1, state);
        store.Add(line);
        var raised = 0;
        store.Changed += _ => raised++;

        var result = store.Update(line.LineId, l => l with { State = LineState.Failed });
        await Delivered(store);

        Assert.Equal(LineUpdateResult.RefusedFinal, result);
        Assert.Equal(state, store.Snapshot()[0].State);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task ResultAfterFailedIsDiscarded()
    {
        var store = new SessionLineStore();
        var line = LineTestData.Make(1);
        store.Add(line);
        store.Update(line.LineId, l => l with { State = LineState.Failed });
        await Delivered(store);
        var raised = 0;
        store.Changed += _ => raised++;

        var result = store.Update(line.LineId, l => l with { State = LineState.Translated, TranslatedText = "late" });
        await Delivered(store);

        Assert.Equal(LineUpdateResult.DiscardedAfterFailed, result);
        Assert.Equal(LineState.Failed, store.Snapshot()[0].State);
        Assert.Null(store.Snapshot()[0].TranslatedText);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void ChangeToDisallowedStateOrIdIsRefused()
    {
        var store = new SessionLineStore();
        var line = LineTestData.Make(1);
        store.Add(line);

        Assert.Equal(
            LineUpdateResult.RefusedTransition,
            store.Update(line.LineId, l => l with { State = LineState.SameLanguage }));
        Assert.Equal(
            LineUpdateResult.RefusedTransition,
            store.Update(line.LineId, l => l with { LineId = new LineId(2, 2) }));
        Assert.Equal(LineState.Pending, store.Snapshot()[0].State);
    }

    [Fact]
    public async Task ConcurrentAddsAndUpdatesKeepEveryLineOnceWithOneEventEach()
    {
        var store = new SessionLineStore();
        var events = 0;
        store.Changed += _ => Interlocked.Increment(ref events);
        const int count = 400;

        await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
        {
            var line = LineTestData.Make(i);
            store.Add(line);
            store.Update(line.LineId, l => l with { State = LineState.Translated, TranslatedText = "t" });
        })));
        await Delivered(store);

        var lines = store.Snapshot();
        Assert.Equal(count, lines.Count);
        Assert.Equal(count, lines.Select(l => l.LineId).Distinct().Count());
        Assert.All(lines, l => Assert.Equal(LineState.Translated, l.State));
        Assert.Equal(count * 2, events);
    }

    [Fact]
    public async Task EventsArriveInTheOrderTheChangesWereMade()
    {
        var store = new SessionLineStore();
        var changes = new List<LineChange>();
        store.Changed += changes.Add;
        const int count = 400;

        await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
        {
            var line = LineTestData.Make(i);
            store.Add(line);
            store.Update(line.LineId, l => l with { State = LineState.Translated, TranslatedText = "t" });
        })));
        await Delivered(store);

        Assert.Equal(
            store.Snapshot().Select(l => l.LineId),
            changes.Where(c => c.Kind == LineChangeKind.Added).Select(c => c.Line.LineId));
        Assert.All(changes.GroupBy(c => c.Line.LineId), line => Assert.Equal(
            [(LineChangeKind.Added, LineState.Pending), (LineChangeKind.Updated, LineState.Translated)],
            line.Select(c => (c.Kind, c.Line.State))));
    }

    [Fact]
    public async Task BlockedSubscriberDoesNotDelayAddOrUpdateAndFlushWaitsForIt()
    {
        var store = new SessionLineStore();
        using var release = new ManualResetEventSlim();
        var changes = new List<LineChange>();
        store.Changed += change =>
        {
            release.Wait(Wait);
            changes.Add(change);
        };
        var line = LineTestData.Make(1);

        await Task.Run(
            () =>
            {
                store.Add(line);
                store.Fail(line.LineId);
                store.Add(LineTestData.Make(2));
            },
            TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);
        var flush = store.FlushAsync(TestContext.Current.CancellationToken);

        Assert.False(flush.IsCompleted);
        Assert.Empty(changes);
        release.Set();
        await flush.WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.Equal([1, 1, 2], changes.Select(c => c.Line.LineId.Sequence));
    }

    [Fact]
    public async Task FlushCanBeCancelledWhileASubscriberIsBlocked()
    {
        var store = new SessionLineStore();
        using var release = new ManualResetEventSlim();
        store.Changed += _ => release.Wait(Wait);
        store.Add(LineTestData.Make(1));
        using var cancellation = new CancellationTokenSource();

        var flush = store.FlushAsync(cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => flush);
        release.Set();
        await Delivered(store);
    }

    [Fact]
    public void FlushOfAnIdleStoreIsAlreadyComplete() =>
        Assert.True(new SessionLineStore().FlushAsync(TestContext.Current.CancellationToken).IsCompletedSuccessfully);

    [Fact]
    public async Task FailingSubscriberIsReportedAndStopsNoDelivery()
    {
        var store = new SessionLineStore();
        var faults = new List<SessionFault>();
        var delivered = new List<LineChange>();
        store.Faulted += faults.Add;
        store.Changed += _ => throw new InvalidOperationException();
        store.Changed += delivered.Add;

        store.Add(LineTestData.Make(1));
        store.Add(LineTestData.Make(2));
        await Delivered(store);

        Assert.Equal(2, delivered.Count);
        Assert.Equal(
            Enumerable.Repeat(new SessionFault(SessionLineStore.Component, nameof(InvalidOperationException)), 2),
            faults);
    }

    [Fact]
    public async Task FailPendingFailsOnlyPendingLinesAndRefusesLaterResults()
    {
        var store = new SessionLineStore();
        store.Add(LineTestData.Make(1));
        store.Add(LineTestData.Make(2, LineState.SameLanguage));
        store.Add(LineTestData.Make(3));
        var changes = new List<LineChange>();
        store.Changed += changes.Add;

        Assert.Equal(2, store.FailPending());
        var late = store.Update(
            LineTestData.Make(3).LineId,
            l => l with { State = LineState.Translated, TranslatedText = "late" });
        await Delivered(store);

        Assert.Equal(LineUpdateResult.DiscardedAfterFailed, late);
        Assert.Equal(
            [LineState.Failed, LineState.SameLanguage, LineState.Failed],
            store.Snapshot().Select(l => l.State));
        Assert.Equal([1, 3], changes.Select(c => c.Line.LineId.Sequence));
    }

    [Fact]
    public void FailRefusesALineThatIsNotPending()
    {
        var store = new SessionLineStore();
        store.Add(LineTestData.Make(1, LineState.Translated));
        store.Add(LineTestData.Make(2));

        Assert.Equal(LineUpdateResult.RefusedFinal, store.Fail(LineTestData.Make(1).LineId));
        Assert.Equal(LineUpdateResult.Applied, store.Fail(LineTestData.Make(2).LineId));
        Assert.Equal(LineUpdateResult.DiscardedAfterFailed, store.Fail(LineTestData.Make(2).LineId));
        Assert.Equal(LineUpdateResult.NotFound, store.Fail(new LineId(9, 9)));
    }

    private static Task Delivered(SessionLineStore store) =>
        store.FlushAsync(TestContext.Current.CancellationToken).WaitAsync(Wait, TestContext.Current.CancellationToken);
}
