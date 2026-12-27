using Gloaming.EventReactions;

namespace Gloaming.EventReactions.Tests;

public sealed class DispatcherTests
{
    private sealed class SalesModule;

    private sealed class OtherModule;

    private sealed record Submitted(int Id);

    private sealed record Allocated(int Id);

    private readonly record struct Imported(int Count);

    [Fact]
    public void ValueRecord_WithoutAMarkerOrBaseClass_IsDispatched()
    {
        int imported = 0;
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Imported>(new Reaction<Imported>(eventData => imported += eventData.Count));
        var pending = new PendingEvents();
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, pending);
        pending.Raise(new Imported(3));
        pending.Raise(new Imported(4));
        dispatcher.Dispatch(Sources.None);
        Assert.Equal(7, imported);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cascade_FromReactionsIntoNewSources_DrainsInOrderBeforeReturning(
        bool asynchronous
    )
    {
        var trace = new List<string>();
        var sink = new PendingEvents();
        var sources = new List<PendingEvents>();
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new Reaction<Submitted>(eventData =>
            {
                trace.Add("reserve-" + eventData.Id);
                var recipient = new PendingEvents();
                recipient.Raise(new Allocated(eventData.Id));
                sources.Add(recipient);
            })
        );
        registry.Add<Submitted>(
            new Reaction<Submitted>(eventData => trace.Add("receipt-" + eventData.Id))
        );
        registry.Add<Allocated>(
            new Reaction<Allocated>(eventData => trace.Add("allocation-" + eventData.Id))
        );
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, sink, 6);
        sink.Raise(new Submitted(1));
        sink.Raise(new Submitted(2));
        if (asynchronous)
            await dispatcher.DispatchAsync(
                new Sources(() => sources),
                TestContext.Current.CancellationToken
            );
        else
            dispatcher.Dispatch(new Sources(() => sources));

        Assert.Equal(
            ["reserve-1", "receipt-1", "reserve-2", "receipt-2", "allocation-1", "allocation-2"],
            trace
        );
        Assert.Equal(0, sink.Count);
        Assert.All(sources, source => Assert.Equal(0, source.Count));
        dispatcher.Dispatch(new Sources(() => sources));
        Assert.Equal(6, trace.Count);
        sink.Raise(new Submitted(3));
        dispatcher.Dispatch(new Sources(() => sources));
        Assert.Equal(["reserve-3", "receipt-3", "allocation-3"], trace.TakeLast(3));
    }

    [Fact]
    public void EqualEvents_FromASourceListedTwice_AreEachHandledOnce()
    {
        int calls = 0;
        var source = new PendingEvents();
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(new Reaction<Submitted>(_ => calls++));
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, source);
        var submitted = new Submitted(1);
        source.Raise(submitted);
        source.Raise(submitted);
        dispatcher.Dispatch(new Sources(() => [source, source]));
        Assert.Equal(2, calls);
        Assert.Equal(0, source.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureOrder_WithSourcesCollectedInReverse_IsKept(bool asynchronous)
    {
        var trace = new List<int>();
        var sink = new PendingEvents();
        var first = new PendingEvents();
        var second = new PendingEvents();
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(new Reaction<Submitted>(eventData => trace.Add(eventData.Id)));
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, sink);
        first.Raise(new Submitted(1));
        second.Raise(new Submitted(2));
        first.Raise(new Submitted(3));
        sink.Raise(new Submitted(4));
        second.Raise(new Submitted(5));

        if (asynchronous)
            await dispatcher.DispatchAsync(
                new Sources(() => [second, first, second]),
                TestContext.Current.CancellationToken
            );
        else
            dispatcher.Dispatch(new Sources(() => [second, first, second]));

        Assert.Equal([1, 2, 3, 4, 5], trace);
        Assert.Equal(0, first.Count);
        Assert.Equal(0, second.Count);
        Assert.Equal(0, sink.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownstreamEvents_AcrossNewSourcesAndTheSink_KeepCaptureOrder(
        bool asynchronous
    )
    {
        var trace = new List<string>();
        var sink = new PendingEvents();
        var sources = new List<PendingEvents>();
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new Reaction<Submitted>(eventData =>
            {
                trace.Add("submitted-" + eventData.Id);
                var first = new PendingEvents();
                var second = new PendingEvents();
                first.Raise(new Allocated(eventData.Id * 10 + 1));
                sink.Raise(new Allocated(eventData.Id * 10 + 2));
                second.Raise(new Allocated(eventData.Id * 10 + 3));
                // Neither source enumeration nor sink priority represents capture order.
                sources.Insert(0, first);
                sources.Insert(0, second);
            })
        );
        registry.Add<Allocated>(
            new Reaction<Allocated>(eventData => trace.Add("allocated-" + eventData.Id))
        );
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, sink);
        sink.Raise(new Submitted(1));
        sink.Raise(new Submitted(2));

        if (asynchronous)
            await dispatcher.DispatchAsync(
                new Sources(() => sources),
                TestContext.Current.CancellationToken
            );
        else
            dispatcher.Dispatch(new Sources(() => sources));

        Assert.Equal(
            [
                "submitted-1",
                "submitted-2",
                "allocated-11",
                "allocated-12",
                "allocated-13",
                "allocated-21",
                "allocated-22",
                "allocated-23",
            ],
            trace
        );
    }

    [Fact]
    public void SharedEvent_RaisedInOneModule_ReachesOnlyThatModulesReactions()
    {
        int firstCalls = 0,
            secondCalls = 0;
        var firstRegistry = new EventReactionRegistry<SalesModule>();
        var secondRegistry = new EventReactionRegistry<OtherModule>();
        firstRegistry.Add<Submitted>(new Reaction<Submitted>(_ => firstCalls++));
        secondRegistry.Add<Submitted>(new Reaction<Submitted>(_ => secondCalls++));
        var first = new EventReactionDispatcher<SalesModule>(firstRegistry, new());
        var second = new EventReactionDispatcher<OtherModule>(secondRegistry, new());
        first.Sink.Raise(new Submitted(1));
        first.Dispatch(Sources.None);
        Assert.Equal(1, firstCalls);
        Assert.Equal(0, secondCalls);
        second.Sink.Raise(new Submitted(2));
        second.Dispatch(Sources.None);
        Assert.Equal(1, secondCalls);
    }

    [Fact]
    public void Reaction_AddedAfterTheDispatcherIsBuilt_IsRejectedAndItsEventFailsDispatch()
    {
        var registry = new EventReactionRegistry<SalesModule>();
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, new());
        Assert.Throws<InvalidOperationException>(() =>
            registry.Add<Submitted>(new Reaction<Submitted>(_ => { }))
        );
        dispatcher.Sink.Raise(new Submitted(1));
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
        Assert.Equal(0, dispatcher.PendingCount);
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
    }

    [Fact]
    public void ReactionInstance_AddedTwice_IsRejected()
    {
        var reaction = new Reaction<Submitted>(_ => { });
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(reaction);
        Assert.Throws<InvalidOperationException>(() => registry.Add<Submitted>(reaction));
    }

    [Fact]
    public void Batch_WhenAReactionFails_IsAlreadyClearedAndDispatchStaysFailed()
    {
        var source = new PendingEvents();
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new Reaction<Submitted>(_ =>
            {
                Assert.Equal(0, source.Count);
                throw new InvalidOperationException("reject");
            })
        );
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, source);
        source.Raise(new Submitted(1));
        source.Raise(new Submitted(2));
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
        Assert.Equal(0, source.Count);
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
    }

    [Fact]
    public void CascadingCycle_BeyondTheInvocationLimit_FailsTheDispatch()
    {
        int calls = 0;
        var sink = new PendingEvents();
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new Reaction<Submitted>(eventData =>
            {
                calls++;
                sink.Raise(eventData);
            })
        );
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, sink, 3);
        sink.Raise(new Submitted(1));
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
        Assert.Equal(3, calls);
    }

    [Fact]
    public void InvocationCount_ExactlyAtTheLimit_LetsTheDispatchComplete()
    {
        var registry = new EventReactionRegistry<SalesModule>();
        int calls = 0;
        registry.Add<Submitted>(new Reaction<Submitted>(_ => calls++));
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, new(), 1);
        dispatcher.Sink.Raise(new Submitted(1));
        dispatcher.Dispatch(Sources.None);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void NestedDispatch_SwallowedInAReaction_StillFailsTheOuterDispatch()
    {
        EventReactionDispatcher<SalesModule>? dispatcher = null;
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new Reaction<Submitted>(_ =>
                Assert.Throws<InvalidOperationException>(() => dispatcher!.Dispatch(Sources.None))
            )
        );
        dispatcher = new(registry, new());
        dispatcher.Sink.Raise(new Submitted(1));
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NestedDispatch_SwallowedDuringCollection_FailsTheOuterDispatchBeforeAnyReaction(
        bool asynchronous,
        bool hasPendingEvents
    )
    {
        int calls = 0;
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(new Reaction<Submitted>(_ => calls++));
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, new());
        if (hasPendingEvents)
            dispatcher.Sink.Raise(new Submitted(1));

        IEnumerable<PendingEvents> Collect()
        {
            Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
            return [];
        }

        if (asynchronous)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                dispatcher.DispatchAsync(
                    new Sources(Collect),
                    TestContext.Current.CancellationToken
                )
            );
        else
            Assert.Throws<InvalidOperationException>(() =>
                dispatcher.Dispatch(new Sources(Collect))
            );

        Assert.Equal(0, calls);
        Assert.Throws<InvalidOperationException>(() => dispatcher.Dispatch(Sources.None));
    }

    [Fact]
    public async Task AsyncOnlyReaction_UnderSyncOrAsyncDispatch_RunsOnlyUnderAsync()
    {
        int calls = 0;
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new AsyncOnly(_ =>
            {
                calls++;
                return Task.CompletedTask;
            })
        );
        var sync = new EventReactionDispatcher<SalesModule>(registry, new());
        sync.Sink.Raise(new Submitted(1));
        Assert.Throws<InvalidOperationException>(() => sync.Dispatch(Sources.None));
        Assert.Equal(0, calls);
        var async = new EventReactionDispatcher<SalesModule>(registry, new());
        async.Sink.Raise(new Submitted(1));
        await async.DispatchAsync(Sources.None, TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CancelledToken_BeforeDispatch_LeavesEventsPending()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var sink = new PendingEvents();
        sink.Raise(new Submitted(1));
        var dispatcher = new EventReactionDispatcher<SalesModule>(new(), sink);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatcher.DispatchAsync(Sources.None, cancellation.Token)
        );
        Assert.Equal(1, sink.Count);
    }

    [Fact]
    public async Task Cancellation_InTheFirstOfTwoReactions_StopsTheSecondFromRunning()
    {
        using var cancellation = new CancellationTokenSource();
        int secondCalls = 0;
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(new Reaction<Submitted>(_ => cancellation.Cancel()));
        registry.Add<Submitted>(new Reaction<Submitted>(_ => secondCalls++));
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, new());
        dispatcher.Sink.Raise(new Submitted(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatcher.DispatchAsync(Sources.None, cancellation.Token)
        );
        Assert.Equal(0, secondCalls);
    }

    [Fact]
    public async Task Dispatcher_AfterACancelledReaction_RejectsTheNextDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        int calls = 0;
        var registry = new EventReactionRegistry<SalesModule>();
        registry.Add<Submitted>(
            new AsyncOnly(_ =>
            {
                calls++;
                cancellation.Cancel();
                return Task.FromCanceled(cancellation.Token);
            })
        );
        var dispatcher = new EventReactionDispatcher<SalesModule>(registry, new());
        dispatcher.Sink.Raise(new Submitted(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatcher.DispatchAsync(Sources.None, cancellation.Token)
        );

        dispatcher.Sink.Raise(new Submitted(2));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.DispatchAsync(Sources.None, TestContext.Current.CancellationToken)
        );
        Assert.Equal(1, calls);
    }

    private sealed class Reaction<T>(Action<T> handle)
        : IEventReaction<T>,
            ISynchronousEventReaction<T>
        where T : notnull
    {
        public void Handle(T eventData) => handle(eventData);

        public Task HandleAsync(T eventData, CancellationToken cancellationToken)
        {
            handle(eventData);
            return Task.CompletedTask;
        }
    }

    private sealed class AsyncOnly(Func<Submitted, Task> handle) : IEventReaction<Submitted>
    {
        public Task HandleAsync(Submitted eventData, CancellationToken cancellationToken) =>
            handle(eventData);
    }

    // Test-local source that keeps each case's buffer selection inline.
    private sealed class Sources(Func<IEnumerable<PendingEvents>> collect) : IPendingEventSource
    {
        public static Sources None { get; } = new(() => []);

        public IEnumerable<PendingEvents> Collect() => collect();
    }
}
