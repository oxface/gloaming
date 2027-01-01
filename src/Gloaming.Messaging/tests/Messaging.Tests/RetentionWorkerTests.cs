using System.Data.Common;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.Tests;

// How the workers go round the entries of one table: one batch of one entry in each transaction, by the
// entry's own period. The store is in memory, and the clock stands still while the worker runs.
public sealed class RetentionWorkerTests
{
    private const int BatchSize = 2;
    private const string Producer = "orders";

    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Failure = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Tables => ["outbox", "inbox", "due intents"];

    // The last batch of "a" is full, so a round follows that finds nothing.
    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Backlog_OfSeveralEntries_IsDeletedInTurnsBeforeTheIdleDelay(string table)
    {
        var store = new MemoryStore { Finished = { ["a"] = 4, ["b"] = 1 } };
        await using var worker = Run(table, store, new() { Entries = ForAMonth("a", "b") });

        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 2), ("b", 1), ("a", 2), ("b", 0), ("a", 0), ("b", 0)], store.Committed);
        Assert.Empty(worker.Logs.Alerts());
    }

    // What is left can be a row that another transaction holds.
    [Theory]
    [MemberData(nameof(Tables))]
    public async Task ShortBatch_ThatLeavesRows_IsFollowedByTheIdleDelayAndThenAnotherRound(
        string table
    )
    {
        var store = new MemoryStore { Finished = { ["a"] = 2 }, Held = 1 };
        await using var worker = Run(table, store, new() { Entries = ForAMonth("a") });
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        Assert.Equal([("a", 1)], store.Committed);

        store.Held = 0;
        worker.Clock.Advance(Idle);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("a", 1), ("a", 1)], store.Committed);
    }

    // Rounded down to what the stores take, so that nothing younger than the period goes.
    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Cutoff_OfEachEntry_IsTheHostsInstantLessItsOwnPeriod(string table)
    {
        var clock = new TimerSignallingTimeProvider();
        var whole = new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero).AddMicroseconds(123_456);
        clock.SetUtcNow(whole.AddTicks(7));
        var store = new MemoryStore();
        var list = new EntryList
        {
            Entries =
            [
                new("a", Month),
                new("b", TimeSpan.FromHours(2)),
                new("c", TimeSpan.FromTicks(8)),
                new("d", TimeSpan.MaxValue),
            ],
        };
        await using var worker = Run(table, store, list, clock);

        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal(
            [
                new("a", whole.AddDays(-30), BatchSize),
                new("b", whole.AddHours(-2), BatchSize),
                new("c", whole.AddMicroseconds(-1), BatchSize),
                new("d", DateTimeOffset.MinValue, BatchSize),
            ],
            store.Calls
        );
    }

    // The shorter period would delete what the longer one keeps.
    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Entry_ListedTwice_HasOneTurnAtItsFirstPlaceWithTheLongestPeriod(string table)
    {
        var store = new MemoryStore();
        var list = new EntryList
        {
            Entries =
            [
                new("a", TimeSpan.FromDays(1)),
                new("b", Month),
                new("a", Month),
                new("a", TimeSpan.FromHours(1)),
            ],
        };
        await using var worker = Run(table, store, list);

        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        var cutoff = worker.Clock.GetUtcNow() - Month;
        Assert.Equal([new("a", cutoff, BatchSize), new("b", cutoff, BatchSize)], store.Calls);
    }

    // The two lanes of one subscription are two entries.
    [Fact]
    public async Task InboxLanes_OfTwoProducers_HaveATurnEach()
    {
        var store = new MemoryStore();
        var services = Services("inbox", store);
        services.AddInboxRetentionLanes<Store>([
            new("billing", "orders", Month),
            new("billing", "returns", Month),
        ]);
        await using var worker = new RunningWorker(services, new());

        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal(["orders", "returns"], store.Producers);
    }

    // The broken entry comes first and fails in every round.
    [Theory]
    [InlineData("outbox", "deletion")]
    [InlineData("outbox", "commit")]
    [InlineData("inbox", "deletion")]
    [InlineData("due intents", "deletion")]
    public async Task Entry_WhoseBatchFails_IsLoggedAndHoldsBackNoOtherEntry(
        string table,
        string failing
    )
    {
        var store = new MemoryStore { Finished = { ["broken"] = 1, ["a"] = 3 }, Failing = failing };
        await using var worker = Run(table, store, new() { Entries = ForAMonth("broken", "a") });

        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));
        var alert = Assert.Single(worker.Logs.Alerts());
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Same(store.Fault, alert.Exception);
        Assert.Equal("broken", alert.Values[KeyName(table)]);
        if (table == "inbox")
            Assert.Equal(Producer, alert.Values["ProducerKey"]);

        Assert.Equal(1, store.RolledBack);
        Assert.Empty(store.Committed);

        worker.Clock.Advance(Failure);
        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));
        Assert.Equal([("a", 2)], store.Committed);
        Assert.Equal(2, worker.Logs.Alerts().Length);

        store.Failing = null;
        worker.Clock.Advance(Failure);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        worker.Clock.Advance(Idle);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        Assert.Equal([("a", 2), ("a", 1), ("broken", 1), ("a", 0)], store.Committed);
    }

    // The source throws, or its list breaks after the first entry. Nothing is deleted by a list that
    // was read in part: the rest of it can hold a longer period for the same rows.
    [Theory]
    [InlineData("outbox", false)]
    [InlineData("outbox", true)]
    [InlineData("inbox", true)]
    [InlineData("due intents", true)]
    public async Task List_ThatCannotBeRead_DeletesNothingAndIsReadAgainAfterTheFailureDelay(
        string table,
        bool partway
    )
    {
        var store = new MemoryStore();
        var fault = new IOException("no list");
        var list = new EntryList
        {
            Entries = ForAMonth("a", "a"),
            Fault = fault,
            BreaksPartway = partway,
        };
        await using var worker = Run(table, store, list);
        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));
        var alert = Assert.Single(worker.Logs.Alerts());
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Same(fault, alert.Exception);

        list.Fault = null;
        list.Entries = ForAMonth("b");
        worker.Clock.Advance(Failure);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));

        Assert.Equal([("b", 0)], store.Committed);
    }

    // The entry must not blame what the round before deleted last.
    [Theory]
    [MemberData(nameof(Tables))]
    public async Task Listing_ThatFailsAfterAGoodRound_IsLoggedWithoutAnEntry(string table)
    {
        var store = new MemoryStore();
        var list = new EntryList { Entries = ForAMonth("a") };
        await using var worker = Run(table, store, list);
        Assert.Equal(Idle, await worker.DelayAsync(Idle, Failure));
        Assert.Equal([("a", 0)], store.Committed);

        list.Fault = new IOException("no list");
        worker.Clock.Advance(Idle);
        Assert.Equal(Failure, await worker.DelayAsync(Idle, Failure));

        var alert = Assert.Single(worker.Logs.Alerts());
        Assert.Same(list.Fault, alert.Exception);
        Assert.DoesNotContain(KeyName(table), alert.Values.Keys);
        Assert.DoesNotContain("ProducerKey", alert.Values.Keys);
    }

    [Theory]
    [InlineData("outbox", typeof(IOutboxRetentionSource<Store>))]
    [InlineData("outbox", typeof(IOutboxRetention<Store>))]
    [InlineData("outbox", typeof(IInboxTransactionSource<Store>))]
    [InlineData("inbox", typeof(IInboxRetentionSource<Store>))]
    [InlineData("inbox", typeof(IInboxRetention<Store>))]
    [InlineData("inbox", typeof(IInboxTransactionSource<Store>))]
    [InlineData("due intents", typeof(IDueIntentRetentionSource<Store>))]
    [InlineData("due intents", typeof(IDueIntentRetention<Store>))]
    [InlineData("due intents", typeof(IInboxTransactionSource<Store>))]
    public async Task Service_ThatIsNotRegistered_FailsTheStart(string table, Type missing)
    {
        var services = Services(table, new MemoryStore());
        services.AddLogging();
        services.AddOutboxRetentionRoutes<Store>([new("a", Month)]);
        services.AddInboxRetentionLanes<Store>([new("a", Producer, Month)]);
        services.AddDueIntentRetentionScopes<Store>([new("a", Month)]);
        services.Remove(Assert.Single(services, item => item.ServiceType == missing));
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<IHostedService>();

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            worker.StartAsync(Token)
        );

        Assert.Contains(missing.Name, refusal.Message);
        Assert.Null(Assert.IsAssignableFrom<BackgroundService>(worker).ExecuteTask);
    }

    private static Entry[] ForAMonth(params string[] keys) =>
        [.. keys.Select(key => new Entry(key, Month))];

    // The name under which the log entry of a failed batch has the entry's key.
    private static string KeyName(string table) =>
        table switch
        {
            "outbox" => "RouteKey",
            "inbox" => "SubscriptionKey",
            _ => "ScopeKey",
        };

    private static RunningWorker Run(
        string table,
        MemoryStore store,
        EntryList list,
        TimerSignallingTimeProvider? clock = null
    )
    {
        var services = Services(table, store);
        services.AddSingleton<IOutboxRetentionSource<Store>>(list);
        services.AddSingleton<IInboxRetentionSource<Store>>(list);
        services.AddSingleton<IDueIntentRetentionSource<Store>>(list);
        return new(services, clock ?? new());
    }

    private static ServiceCollection Services(string table, MemoryStore store)
    {
        var polling = new WorkerPollingOptions { IdleDelay = Idle, FailureDelay = Failure };
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxRetention<Store>>(store);
        services.AddSingleton<IInboxRetention<Store>>(store);
        services.AddSingleton<IDueIntentRetention<Store>>(store);
        services.AddSingleton<IInboxTransactionSource<Store>>(store);
        _ = table switch
        {
            "outbox" => services.AddOutboxRetentionWorker<Store>(polling, BatchSize),
            "inbox" => services.AddInboxRetentionWorker<Store>(polling, BatchSize),
            _ => services.AddDueIntentRetentionWorker<Store>(polling, BatchSize),
        };
        return services;
    }

    private sealed class Store;

    private sealed record Entry(string Key, TimeSpan Period);

    private sealed record Call(string Key, DateTimeOffset Cutoff, int BatchSize);

    // One list for whichever table the worker is for.
    private sealed class EntryList
        : IOutboxRetentionSource<Store>,
            IInboxRetentionSource<Store>,
            IDueIntentRetentionSource<Store>
    {
        public Entry[] Entries { get; set; } = [];

        public Exception? Fault { get; set; }

        // Whether the fault comes after the first entry, and not from the call.
        public bool BreaksPartway { get; init; }

        public Task<IReadOnlyList<OutboxRetentionRoute>> ListRoutesAsync(
            CancellationToken cancellationToken
        ) => ListAsync<OutboxRetentionRoute>(entry => new(entry.Key, entry.Period));

        public Task<IReadOnlyList<InboxRetentionLane>> ListLanesAsync(
            CancellationToken cancellationToken
        ) => ListAsync<InboxRetentionLane>(entry => new(entry.Key, Producer, entry.Period));

        public Task<IReadOnlyList<DueIntentRetentionScope>> ListScopesAsync(
            CancellationToken cancellationToken
        ) => ListAsync<DueIntentRetentionScope>(entry => new(entry.Key, entry.Period));

        private Task<IReadOnlyList<T>> ListAsync<T>(Func<Entry, T> create)
        {
            if (Fault is null)
                return Task.FromResult<IReadOnlyList<T>>([.. Entries.Select(create)]);

            return BreaksPartway
                ? Task.FromResult<IReadOnlyList<T>>(new BrokenList<T>(create(Entries[0]), Fault))
                : throw Fault;
        }
    }

    // Counts the finished rows of each entry. A batch counts only once its transaction commits. The
    // entry "broken" fails in the step that the test names.
    private sealed class MemoryStore
        : IOutboxRetention<Store>,
            IInboxRetention<Store>,
            IDueIntentRetention<Store>,
            IInboxTransactionSource<Store>
    {
        private (string Key, int Count)? _open;

        public Dictionary<string, int> Finished { get; } = [];

        // How many of them a batch has to pass.
        public int Held { get; set; }

        public List<(string Key, int Count)> Committed { get; } = [];

        public List<Call> Calls { get; } = [];

        public List<string> Producers { get; } = [];

        public int RolledBack { get; private set; }

        public string? Failing { get; set; }

        public IOException Fault { get; } = new("broken");

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IInboxTransaction>(new MemoryTransaction(this));

        public Task<int> DeleteDispatchedBatchAsync(
            DbTransaction transaction,
            string routeKey,
            DateTimeOffset dispatchedBefore,
            int batchSize,
            CancellationToken cancellationToken
        ) => DeleteAsync(routeKey, dispatchedBefore, batchSize);

        public Task<int> DeleteProcessedBatchAsync(
            DbTransaction transaction,
            string subscriptionKey,
            string producerKey,
            DateTimeOffset processedBefore,
            int batchSize,
            CancellationToken cancellationToken
        )
        {
            Producers.Add(producerKey);
            return DeleteAsync(subscriptionKey, processedBefore, batchSize);
        }

        public Task<int> DeleteClosedBatchAsync(
            DbTransaction transaction,
            string scopeKey,
            DateTimeOffset closedBefore,
            int batchSize,
            CancellationToken cancellationToken
        ) => DeleteAsync(scopeKey, closedBefore, batchSize);

        private Task<int> DeleteAsync(string key, DateTimeOffset cutoff, int batchSize)
        {
            // One batch in each transaction.
            Assert.Null(_open);
            Calls.Add(new(key, cutoff, batchSize));
            int count = Math.Min(batchSize, Finished.GetValueOrDefault(key) - Held);
            count = Math.Max(count, 0);
            _open = (key, count);
            return Failing == "deletion" && key == "broken" ? throw Fault : Task.FromResult(count);
        }

        private sealed class MemoryTransaction(MemoryStore store) : IInboxTransaction
        {
            public DbTransaction Transaction => null!;

            public Task CommitAsync()
            {
                var (key, count) = store._open!.Value;
                if (store.Failing == "commit" && key == "broken")
                    throw store.Fault;

                store.Finished[key] = store.Finished.GetValueOrDefault(key) - count;
                store.Committed.Add((key, count));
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
