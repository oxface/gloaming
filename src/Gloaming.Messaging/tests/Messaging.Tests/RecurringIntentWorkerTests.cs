using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// How the worker goes round the generations of one store: one planning of one generation in each
// transaction. The store is in memory, and the clock stands still while the worker runs.
public sealed class RecurringIntentWorkerTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);

    private static readonly RecurringGeneration A = Generation("a");
    private static readonly RecurringGeneration B = Generation("b");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The third round still plans, but leaves nothing for a fourth.
    [Fact]
    public async Task Backlog_OfSeveralGenerations_IsPlannedInTurnsBeforeTheIdleDelay()
    {
        var store = new MemoryStore { Passed = { [A.Key] = 5, [B.Key] = 1 } };
        await using var worker = Run(store, Fixed(A, B));

        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 2), ("b", 1), ("a", 2), ("b", 0), ("a", 1), ("b", 0)], store.Committed);
        Assert.Empty(worker.Logs.Alerts());
    }

    [Fact]
    public async Task Occurrence_ThatPassesAfterAnIdleRound_IsPlannedOnceTheIdleDelayHasPassed()
    {
        var store = new MemoryStore();
        await using var worker = Run(store, Fixed(A));
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        store.Passed[A.Key] = 1;

        worker.Clock.Advance(Idle);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 0), ("a", 1)], store.Committed);
    }

    // The broken generation comes first and fails in every round.
    [Theory]
    [InlineData("planning")]
    [InlineData("commit")]
    public async Task Generation_WhosePlanningFails_IsLoggedAndHoldsBackNoOtherGeneration(
        string failing
    )
    {
        var broken = Generation("broken");
        var store = new MemoryStore
        {
            Passed = { [broken.Key] = 1, [A.Key] = 3 },
            Failing = failing,
        };
        await using var worker = Run(store, Fixed(broken, A));

        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));
        var alert = Assert.Single(worker.Logs.Alerts());
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Same(store.Fault, alert.Exception);
        Assert.Equal(broken.Key.ScopeKey, alert.Values["ScopeKey"]);
        Assert.Equal(broken.Key.ScheduleId, alert.Values["ScheduleId"]);
        Assert.Equal(broken.Key.GenerationId, alert.Values["GenerationId"]);
        Assert.Equal(1, store.RolledBack);
        Assert.Empty(store.Committed);

        worker.Clock.Advance(Failure);
        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 2)], store.Committed);
        Assert.Equal(2, worker.Logs.Alerts().Length);

        // The rest of this round leaves no more work, and the next one comes back to the broken one.
        store.Failing = null;
        worker.Clock.Advance(Failure);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        worker.Clock.Advance(Idle);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 2), ("a", 1), ("broken", 1), ("a", 0)], store.Committed);
    }

    [Fact]
    public async Task Generations_ThatTheSourceChanges_CountFromTheNextRound()
    {
        var store = new MemoryStore();
        var source = new ChangingGenerations();
        await using var worker = Run(store, Listed(source));
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        Assert.Empty(store.Committed);

        source.Generations = [B];
        worker.Clock.Advance(Idle);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("b", 0)], store.Committed);
    }

    // The source throws, or its list breaks after the first generation. It is asked again before
    // anything is planned, so a generation that it no longer lists isn't.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generations_ThatCannotBeListed_AreListedAgainAfterTheFailureDelay(
        bool partway
    )
    {
        var store = new MemoryStore();
        var fault = new IOException("no list");
        var source = new ChangingGenerations
        {
            Generations = new BrokenList<RecurringGeneration>(A, fault),
            Fault = partway ? null : fault,
        };
        await using var worker = Run(store, Listed(source));
        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));
        var alert = Assert.Single(worker.Logs.Alerts());
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Same(fault, alert.Exception);

        source.Fault = null;
        source.Generations = [B];
        worker.Clock.Advance(Failure);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("b", 0)], store.Committed);
    }

    // The entry must not blame the generation that the round before planned last.
    [Fact]
    public async Task Listing_ThatFailsAfterAGoodRound_IsLoggedWithoutAGeneration()
    {
        var store = new MemoryStore();
        var source = new ChangingGenerations { Generations = [A] };
        await using var worker = Run(store, Listed(source));
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        Assert.Equal([("a", 0)], store.Committed);

        source.Fault = new IOException("no list");
        worker.Clock.Advance(Idle);
        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));

        var alert = Assert.Single(worker.Logs.Alerts());
        Assert.Same(source.Fault, alert.Exception);
        Assert.DoesNotContain("ScopeKey", alert.Values.Keys);
        Assert.DoesNotContain("ScheduleId", alert.Values.Keys);
        Assert.DoesNotContain("GenerationId", alert.Values.Keys);
    }

    // A source can build its generations anew for each row, so the key decides and not the object.
    [Fact]
    public async Task Generation_ListedTwice_HasOneTurnInEachRoundAtItsFirstPlace()
    {
        var store = new MemoryStore { Passed = { [A.Key] = 3 } };
        var again = new RecurringGeneration(
            new(A.Key.ScopeKey, A.Key.ScheduleId, A.Key.GenerationId),
            A.Calendar,
            A.Missed,
            A.EnvelopeFactory
        );
        await using var worker = Run(store, Fixed(A, B, again));

        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 2), ("b", 0), ("a", 1), ("b", 0)], store.Committed);
    }

    // The store refuses a finer instant, and a real clock nearly always has one.
    [Fact]
    public async Task Planning_OfAListedGeneration_GetsItsPartsAndTheWholeMicrosecondBefore()
    {
        var store = new MemoryStore();
        var clock = new TimerSignallingTimeProvider();
        var whole = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero).AddMicroseconds(123_456);
        clock.SetUtcNow(whole.AddTicks(7));
        await using var worker = Run(store, Fixed(A), clock);

        await worker.DelayAsync(Idle, Failure);

        Assert.Equal(
            new(A.Key, A.Calendar, A.Missed, whole, 2, A.EnvelopeFactory),
            Assert.Single(store.Calls)
        );
    }

    [Theory]
    [InlineData(typeof(IRecurringGenerationSource<Store>))]
    [InlineData(typeof(IRecurringIntents<Store>))]
    [InlineData(typeof(IInboxTransactionSource<Store>))]
    public async Task Service_ThatIsNotRegistered_FailsTheStart(Type missing)
    {
        var services = Services(new MemoryStore());
        services.AddLogging().AddRecurringGenerations<Store>([A]);
        services.Remove(Assert.Single(services, item => item.ServiceType == missing));
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.StartAsync(Token)
        );

        Assert.Contains(missing.Name, refusal.Message);
        Assert.Null(Assert.IsAssignableFrom<BackgroundService>(worker).ExecuteTask);
    }

    private static RecurringGeneration Generation(string scopeKey) =>
        new(
            new(scopeKey, Guid.NewGuid(), Guid.NewGuid()),
            new IntervalRecurrenceCalendar(
                "hourly-v1",
                DateTimeOffset.UnixEpoch,
                TimeSpan.FromHours(1)
            ),
            MissedOccurrences.CatchUp(2),
            new EnvelopeFactory(occurrence =>
                new(occurrence.MessageId, "route", "name", 1, JsonElement.Parse("{}"))
            )
        );

    private static Action<IServiceCollection> Fixed(params RecurringGeneration[] generations) =>
        services => services.AddRecurringGenerations<Store>(generations);

    private static Action<IServiceCollection> Listed(ChangingGenerations source) =>
        services => services.AddSingleton<IRecurringGenerationSource<Store>>(source);

    private static RunningWorker Run(
        MemoryStore store,
        Action<IServiceCollection> registerGenerations,
        TimerSignallingTimeProvider? clock = null
    )
    {
        var services = Services(store);
        registerGenerations(services);
        return new(services, clock ?? new());
    }

    private static ServiceCollection Services(MemoryStore store)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRecurringIntents<Store>>(store);
        services.AddSingleton<IInboxTransactionSource<Store>>(store);
        services.AddRecurringIntentWorker<Store>(
            new() { IdleDelay = Idle, FailureDelay = Failure },
            maxExamined: 2
        );
        return services;
    }

    private sealed class Store;

    private sealed record Call(
        RecurringIntentKey Key,
        IRecurrenceCalendar Calendar,
        MissedOccurrences Missed,
        DateTimeOffset ObservedAt,
        int MaxExamined,
        IRecurrenceEnvelopeFactory EnvelopeFactory
    );

    private sealed class ChangingGenerations : IRecurringGenerationSource<Store>
    {
        public IReadOnlyList<RecurringGeneration> Generations { get; set; } = [];

        public Exception? Fault { get; set; }

        public Task<IReadOnlyList<RecurringGeneration>> ListGenerationsAsync(
            CancellationToken cancellationToken
        ) => Fault is null ? Task.FromResult(Generations) : throw Fault;
    }

    // Counts the passed occurrences of each generation. A planning counts only once its transaction
    // commits. The generation in the scope "broken" fails in the step that the test names.
    private sealed class MemoryStore : IRecurringIntents<Store>, IInboxTransactionSource<Store>
    {
        private (RecurringIntentKey Key, int Count)? _open;

        public Dictionary<RecurringIntentKey, int> Passed { get; } = [];

        public List<(string Scope, int Count)> Committed { get; } = [];

        public List<Call> Calls { get; } = [];

        public int RolledBack { get; private set; }

        public string? Failing { get; set; }

        public IOException Fault { get; } = new("broken");

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IInboxTransaction>(new MemoryTransaction(this));

        public Task<RecurrencePlan> PlanAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed,
            DateTimeOffset observedAt,
            int maxExamined,
            IRecurrenceEnvelopeFactory envelopeFactory,
            CancellationToken cancellationToken
        )
        {
            // One planning in each transaction.
            Assert.Null(_open);
            Calls.Add(new(key, calendar, missed, observedAt, maxExamined, envelopeFactory));
            int passed = Passed.GetValueOrDefault(key);
            int count = Math.Min(maxExamined, passed);
            _open = (key, count);
            if (Failing == "planning" && key.ScopeKey == "broken")
                throw Fault;

            return Task.FromResult(new RecurrencePlan(count, count, passed > count));
        }

        public Task RegisterAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            IRecurrenceCalendar calendar,
            MissedOccurrences missed,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<RecurrenceStop> StopAsync(
            DbTransaction transaction,
            RecurringIntentKey key,
            int maxCount,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        private sealed class MemoryTransaction(MemoryStore store) : IInboxTransaction
        {
            public DbTransaction Transaction => null!;

            public Task CommitAsync()
            {
                var (key, count) = store._open!.Value;
                if (store.Failing == "commit" && key.ScopeKey == "broken")
                    throw store.Fault;

                store.Passed[key] = store.Passed.GetValueOrDefault(key) - count;
                store.Committed.Add((key.ScopeKey, count));
                store._open = null;
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                if (store._open is not null)
                    store.RolledBack++;

                store._open = null;
                return ValueTask.CompletedTask;
            }
        }
    }
}
