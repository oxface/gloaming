using System.Collections.Concurrent;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The hosted retention workers over a module's tables, through each database's EF provider: two hosts
// side by side, and one beside the worker that processes the same table. The retention hosts' clock is a
// day ahead and their period an hour, so their cutoff is always in the future. It spares no finished
// row, and only the state of a row can keep it.
public abstract class EfRetentionBehaviour(
    TestDatabase provider,
    StorageTable outboxTable,
    StorageTable inboxTable,
    StorageTable dueIntentTable
) : EfSchedulingSuite(provider)
{
    private const int BatchSize = 5;
    private const int Meetings = 10;
    private const int Kept = 5;

    // Outlasts the batches that two hosts begin together, so neither finds it drained by the other.
    private const int Backlog = 4 * Meetings * BatchSize;

    private const string Normal = "billing.normal";
    private const string Refused = "billing.refused";
    private const string Later = "billing.later";
    private const string Producer = "orders";
    private const string Unlisted = "billing.unlisted";

    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private static readonly string[] Keys = ["billing.first", "billing.second"];

    private readonly TestDatabase _provider = provider;

    // Registers the package's outbox, inbox and due intents, with the dispatcher, the processor and the
    // three retention roles.
    protected abstract void AddStorage<TPublisher>(IServiceCollection services)
        where TPublisher : class, IMessagePublisher;

    // Both hosts take the same entry at the same moment, each time. A deadlock or a busy database would
    // be a logged failure. The unfinished rows stay, and so do the finished ones of a key that no host
    // lists, which are the oldest.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due intents")]
    public async Task Workers_OfTwoHosts_DeleteTheFinishedRowsOnceWithoutAFailure(string table)
    {
        string connection = await DatabaseAsync();
        await FinishAsync(connection, table, Kept, Unlisted);
        await FinishAsync(connection, table, Backlog, Keys);
        await AddAsync(connection, table, Kept, Normal, Due.AddYears(50));
        using var logs = new RecordingLogs();
        using var meeting = new Meeting(Meetings);
        await using var first = RetentionHost(connection, logs, table, meeting);
        await using var second = RetentionHost(connection, logs, table, meeting);

        await RunAsync([first, second], token =>
            UntilAsync(
                connection,
                async database => await RowsAsync(database, table) <= 2 * Kept,
                token
            )
        );

        Assert.Empty(logs.Alerts());
        await using var observer = Context(connection);
        Assert.Equal(2 * Kept, await RowsAsync(observer, table));
        Assert.Equal(Kept, await RowsAsync(observer, table, Unfinished(table)));
        Assert.Equal(Kept, await RowsAsync(observer, table, $"{KeyColumn(table)} = '{Unlisted}'"));
    }

    // One publication is held, so its batch stays leased while the retention worker deletes everything
    // else that is finished. Deleting a waiting message would lose its publication, and deleting a
    // leased one would leave its completion unconfirmed.
    [Fact]
    public async Task OutboxRetention_BesideTheDispatcher_DeletesOnlyWhatWasPublished()
    {
        string connection = await DatabaseAsync();
        var held = Assert.Single(await AddAsync(connection, "outbox", 1, Normal));
        var normal = await AddAsync(connection, "outbox", Backlog, Normal);
        await AddAsync(connection, "outbox", Kept, Refused);
        await AddAsync(connection, "outbox", Kept, Later);
        using var logs = new RecordingLogs();
        var work = new Work(held);
        await using var dispatching = ProcessingHost(connection, logs, work, services =>
            services
                .AddOutboxWorker<WorkflowDatabase>(Polling(), BatchSize)
                .AddOutboxWorker<WorkflowDatabase>(Polling(), BatchSize)
        );
        await using var retaining = RetentionHost(connection, logs, "outbox");

        await RunAsync([dispatching, retaining], async token =>
        {
            await work.HoldsOne.WaitAsync(token);
            await UntilAsync(
                connection,
                async database =>
                {
                    int leased = await RowsAsync(database, "outbox", "lease_token IS NOT NULL");
                    return leased is > 0 and <= BatchSize
                        && await RowsAsync(database, "outbox") == leased + (2 * Kept);
                },
                token
            );
            work.Release();
            await UntilAsync(
                connection,
                async database =>
                    await RowsAsync(database, "outbox") <= 2 * Kept
                    && await RowsAsync(database, "outbox", "failure_count > 0") == 2 * Kept,
                token
            );
        });

        Assert.Equal(normal.Append(held).Order(), work.Done.Order());
        await AssertKeptAsync(connection, "outbox", logs);
    }

    [Fact]
    public async Task InboxRetention_BesideTheProcessor_DeletesOnlyWhatWasProcessed()
    {
        string connection = await DatabaseAsync();
        var normal = await AddAsync(connection, "inbox", Backlog, Normal);
        await AddAsync(connection, "inbox", Kept, Refused);
        await AddAsync(connection, "inbox", Kept, Later);
        using var logs = new RecordingLogs();
        var work = new Work();
        await using var processing = ProcessingHost(connection, logs, work, services =>
        {
            foreach (string key in Keys)
                services
                    .AddKeyedSingleton<IInboxHandler<WorkflowDatabase>>(key, work)
                    .AddInboxWorker<WorkflowDatabase>(key, Polling());
        });
        await using var retaining = RetentionHost(connection, logs, "inbox");

        await RunAsync([processing, retaining], token =>
            UntilAsync(
                connection,
                async database =>
                    await RowsAsync(database, "inbox") <= 2 * Kept
                    && await RowsAsync(database, "inbox", "failure_count > 0") == 2 * Kept,
                token
            )
        );

        Assert.Equal(normal.Order(), work.Done.Order());
        await AssertKeptAsync(connection, "inbox", logs);
    }

    [Fact]
    public async Task DueIntentRetention_BesideTheReleaser_DeletesOnlyWhatWasReleased()
    {
        string connection = await DatabaseAsync();
        await AddAsync(connection, "due intents", Backlog, Normal, Due);
        await AddAsync(connection, "due intents", Kept, Normal, Due.AddHours(1));
        using var logs = new RecordingLogs();
        await using var releasing = ProcessingHost(connection, logs, new(), services =>
            services
                .AddSingleton<TimeProvider>(new Clock(() => Due))
                .AddDueIntentScopes<WorkflowDatabase>(Keys)
                .AddDueIntentWorker<WorkflowDatabase>(Polling(), BatchSize)
        );
        await using var retaining = RetentionHost(connection, logs, "due intents");

        await RunAsync([releasing, retaining], token =>
            UntilAsync(
                connection,
                async database => await RowsAsync(database, "due intents") <= Kept,
                token
            )
        );

        Assert.Empty(logs.Alerts());
        await using var observer = Context(connection);
        Assert.Equal(Kept, await RowsAsync(observer, "due intents", "closed_at IS NULL"));
        Assert.Equal(Backlog, await RowsAsync(observer, "outbox"));
    }

    // The inbox worker refuses such a context. These run no query or save of it.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due intents")]
    public async Task Worker_OverAContextWithARetryingStrategy_DeletesTheFinishedRows(string table)
    {
        string connection = await DatabaseAsync();
        await FinishAsync(connection, table, 2, Keys);

        await RunOverRetriesAsync(
            connection,
            (services, polling) =>
            {
                services.AddSingleton(new Work());
                services.AddOutboxFailurePolicy<WorkflowDatabase, Policy>();
                services.AddInboxFailurePolicy<WorkflowDatabase, Policy>();
                AddStorage<Publisher>(services);
                AddRetentionWorker(services, table, polling);
            },
            DayAhead()
        );

        await using var observer = Context(connection);
        Assert.Equal(0, await RowsAsync(observer, table));
    }

    // The cutoff of a period that reaches back before the calendar.
    [Theory]
    [InlineData("outbox")]
    [InlineData("inbox")]
    [InlineData("due intents")]
    public async Task Cutoff_AtTheFirstInstant_IsTakenAndDeletesNothing(string table)
    {
        string connection = await DatabaseAsync();
        await FinishAsync(connection, table, 2, Keys);
        await using var host = ProcessingHost(connection, new(), new(), _ => { });
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var cutoff = DateTimeOffset.MinValue;

        foreach (string key in Keys)
            Assert.Equal(
                0,
                await services
                    .GetRequiredService<WorkflowDatabase>()
                    .InTransactionAsync(
                        transaction =>
                            table switch
                            {
                                "outbox" => services
                                    .GetRequiredService<IOutboxRetention<WorkflowDatabase>>()
                                    .DeleteDispatchedBatchAsync(
                                        transaction,
                                        key,
                                        cutoff,
                                        10,
                                        Token
                                    ),
                                "inbox" => services
                                    .GetRequiredService<IInboxRetention<WorkflowDatabase>>()
                                    .DeleteProcessedBatchAsync(
                                        transaction,
                                        key,
                                        Producer,
                                        cutoff,
                                        10,
                                        Token
                                    ),
                                _ => services
                                    .GetRequiredService<IDueIntentRetention<WorkflowDatabase>>()
                                    .DeleteClosedBatchAsync(transaction, key, cutoff, 10, Token),
                            },
                        Token
                    )
            );

        await using var observer = Context(connection);
        Assert.Equal(2, await RowsAsync(observer, table));
    }

    // The database's clock writes when a row was finished, so a host's clock that is to pass that
    // instant counts from the present.
    private static DateTimeOffset DayAhead() => TimeProvider.System.GetUtcNow().AddDays(1);

    private static WorkerPollingOptions Polling() =>
        new() { IdleDelay = TimeSpan.FromMilliseconds(20) };

    private static OutgoingMessage Message(Guid id, string name, string? route = null) =>
        new(id, route ?? Keys[0], name, 1, JsonElement.Parse("{}"));

    private static string Unfinished(string table) =>
        table switch
        {
            "outbox" => "dispatched_at IS NULL",
            "inbox" => "processed_at IS NULL",
            _ => "closed_at IS NULL",
        };

    private static string KeyColumn(string table) =>
        table switch
        {
            "outbox" => "route_key",
            "inbox" => "subscription_key",
            _ => "scope_key",
        };

    // The dead-lettered rows and those that wait for their next attempt, and no worker reported more.
    private async Task AssertKeptAsync(string connection, string table, RecordingLogs logs)
    {
        Assert.DoesNotContain(logs.Alerts(), alert =>
            alert.Category.StartsWith("Gloaming.Messaging.Hosting", StringComparison.Ordinal)
        );
        await using var observer = Context(connection);
        Assert.Equal(2 * Kept, await RowsAsync(observer, table));
        Assert.Equal(Kept, await RowsAsync(observer, table, "dead_lettered_at IS NOT NULL"));
        Assert.Equal(
            Kept,
            await RowsAsync(
                observer,
                table,
                "dead_lettered_at IS NULL AND failure_count = 1 AND " + Unfinished(table)
            )
        );
    }

    // Adds rows under the keys in turn, or under the listed ones without any, in one transaction, and
    // returns their message IDs.
    private async Task<Guid[]> AddAsync(
        string connection,
        string table,
        int count,
        string name,
        DateTimeOffset? dueAt = null,
        params string[] keys
    )
    {
        keys = keys is [] ? Keys : keys;
        Guid[] ids = [.. Enumerable.Range(0, count).Select(_ => Guid.NewGuid())];
        await using var host = ProcessingHost(connection, new(), new(), _ => { });
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await SaveAsync(connection, Guid.NewGuid(), async transaction =>
        {
            foreach (var (index, id) in ids.Index())
            {
                string key = keys[index % keys.Length];
                await (
                    table switch
                    {
                        "outbox" => services
                            .GetRequiredService<IOutbox<WorkflowDatabase>>()
                            .EnqueueAsync(transaction, Message(id, name, key), Token),
                        "inbox" => services
                            .GetRequiredService<IInbox<WorkflowDatabase>>()
                            .ReceiveAsync(
                                transaction,
                                key,
                                new(id, Producer, name, 1, JsonElement.Parse("{}")),
                                Token
                            ),
                        _ => services
                            .GetRequiredService<IDueIntents<WorkflowDatabase>>()
                            .StageAsync(
                                transaction,
                                new(key, Guid.NewGuid(), id),
                                dueAt ?? Due,
                                Message(id, name),
                                Token
                            ),
                    }
                );
            }
        });
        return ids;
    }

    // Adds rows and finishes them as their processing does.
    private async Task FinishAsync(string connection, string table, int count, params string[] keys)
    {
        await AddAsync(connection, table, count, Normal, keys: keys);
        await using var host = ProcessingHost(connection, new(), new(), _ => { });
        await using var scope = host.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var database = services.GetRequiredService<WorkflowDatabase>();
        if (table == "outbox")
        {
            await database.OpenDispatchConnectionAsync(Token);
            var dispatcher = services.GetRequiredService<IOutboxDispatcher<WorkflowDatabase>>();
            for (int done = 0; done < count; done += 20)
                await dispatcher.DispatchAsync(database.Database.GetDbConnection(), 20, Token);

            return;
        }

        foreach (string key in keys)
            for (int done = 0; done < count / keys.Length; done += 100)
                await database.InTransactionAsync<object>(
                    async transaction =>
                        table == "inbox"
                            ? await services
                                .GetRequiredService<IInboxProcessor<WorkflowDatabase>>()
                                .ProcessAsync(transaction, key, new Work(), 100, Token)
                            : await services
                                .GetRequiredService<IDueIntents<WorkflowDatabase>>()
                                .ReleaseAsync(transaction, key, Due, 100, Token),
                    Token
                );
    }

    private ServiceProvider RetentionHost(
        string connection,
        RecordingLogs logs,
        string table,
        Meeting? meeting = null
    )
    {
        // The worker's shortest idle delay is a minute, and the clock makes it 20 milliseconds.
        var polling = new WorkerPollingOptions { IdleDelay = TimeSpan.FromMinutes(1) };
        return ProcessingHost(connection, logs, new(), services =>
        {
            services.AddSingleton<TimeProvider>(new Clock(DayAhead));
            if (meeting is not null)
            {
                services.AddSingleton(meeting);
                services.AddScoped<EfInboxTransactionSource<WorkflowDatabase>>();
                services.AddScoped<IInboxTransactionSource<WorkflowDatabase>, MeetingSource>();
            }

            AddRetentionWorker(services, table, polling);
        });
    }

    private static void AddRetentionWorker(
        IServiceCollection services,
        string table,
        WorkerPollingOptions polling
    )
    {
        _ = table switch
        {
            "outbox" => services
                .AddOutboxRetentionRoutes<WorkflowDatabase>(
                    Keys.Select(key => new OutboxRetentionRoute(key, Hour))
                )
                .AddOutboxRetentionWorker<WorkflowDatabase>(polling, BatchSize),
            "inbox" => services
                .AddInboxRetentionLanes<WorkflowDatabase>(
                    Keys.Select(key => new InboxRetentionLane(key, Producer, Hour))
                )
                .AddInboxRetentionWorker<WorkflowDatabase>(polling, BatchSize),
            _ => services
                .AddDueIntentRetentionScopes<WorkflowDatabase>(
                    Keys.Select(key => new DueIntentRetentionScope(key, Hour))
                )
                .AddDueIntentRetentionWorker<WorkflowDatabase>(polling, BatchSize),
        };
    }

    private ServiceProvider ProcessingHost(
        string connection,
        RecordingLogs logs,
        Work work,
        Action<IServiceCollection> addWorkers
    )
    {
        var services = new ServiceCollection();
        logs.Install(services);
        services.AddDbContext<WorkflowDatabase>(options => Use(options, connection));
        services.AddSingleton(work);
        AddStorage<Publisher>(services);
        services.AddOutboxFailurePolicy<WorkflowDatabase, Policy>();
        services.AddInboxFailurePolicy<WorkflowDatabase, Policy>();
        services.AddEfOutboxConnectionSource<WorkflowDatabase>();
        services.AddScoped<IInboxTransactionSource<WorkflowDatabase>>(
            scope => new EfInboxTransactionSource<WorkflowDatabase>(
                scope.GetRequiredService<WorkflowDatabase>()
            )
        );
        addWorkers(services);
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
    }

    private static async Task RunAsync(
        IEnumerable<ServiceProvider> hosts,
        Func<CancellationToken, Task> untilDone
    )
    {
        IHostedService[] workers =
        [
            .. hosts.SelectMany(host => host.GetServices<IHostedService>()),
        ];
        await Task.WhenAll(workers.Select(worker => worker.StartAsync(Token)));
        try
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Token);
            bounded.CancelAfter(Patience);
            await untilDone(bounded.Token);
        }
        finally
        {
            await Task.WhenAll(workers.Select(worker => worker.StopAsync(Token)));
        }
    }

    private async Task UntilAsync(
        string connection,
        Func<WorkflowDatabase, Task<bool>> condition,
        CancellationToken cancellationToken
    )
    {
        await using var observer = Context(connection);
        while (!await condition(observer))
            await Task.Delay(50, cancellationToken);
    }

    private Task<int> RowsAsync(WorkflowDatabase database, string table, string condition = "1 = 1")
    {
        var stored = table switch
        {
            "outbox" => outboxTable,
            "inbox" => inboxTable,
            _ => dueIntentTable,
        };
        string sql =
            "SELECT CAST(COUNT(*) AS int) AS \"Value\" FROM "
            + _provider.Table(stored.Schema, stored.Name)
            + " WHERE "
            + condition;
        return database.Database.SqlQueryRaw<int>(sql).SingleAsync(Token);
    }

    // What the publisher and the handler did. One message can be held until the test lets it go.
    private sealed class Work(Guid? held = null) : IInboxHandler<WorkflowDatabase>
    {
        private readonly TaskCompletionSource _holds = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private readonly TaskCompletionSource _released = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public ConcurrentQueue<Guid> Done { get; } = [];

        public Task HoldsOne => _holds.Task;

        public void Release() => _released.SetResult();

        public async Task DoAsync(Guid id, string name, CancellationToken cancellationToken)
        {
            if (name != Normal)
                throw new IOException(name);

            if (id == held)
            {
                _holds.SetResult();
                await _released.Task.WaitAsync(cancellationToken);
            }

            Done.Enqueue(id);
        }

        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            DoAsync(delivery.Message.MessageId, delivery.Message.MessageName, cancellationToken);
    }

    private sealed class Publisher(Work work) : IMessagePublisher
    {
        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
            work.DoAsync(message.MessageId, message.MessageName, cancellationToken);
    }

    private sealed class Policy
        : IOutboxFailurePolicy<WorkflowDatabase>,
            IInboxFailurePolicy<WorkflowDatabase>
    {
        public FailureDecision Decide(OutboxFailure failure) => Decide(failure.Message.MessageName);

        public FailureDecision Decide(InboxFailure failure) => Decide(failure.Message.MessageName);

        private static FailureDecision Decide(string name) =>
            name == Refused
                ? new FailureDecision.DeadLetter("refused")
                : new FailureDecision.RetryAfter(TimeSpan.FromDays(1), "later");
    }

    // The test says what time it is, and every delay passes within 20 milliseconds.
    private sealed class Clock(Func<DateTimeOffset> now) : TimeProvider
    {
        private static readonly TimeSpan MaxDelay = TimeSpan.FromMilliseconds(20);

        public override DateTimeOffset GetUtcNow() => now();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        ) => base.CreateTimer(callback, state, dueTime < MaxDelay ? dueTime : MaxDelay, period);
    }
}
