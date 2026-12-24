using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class FailureSupervisionTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task InboxWorker_LosingItsConnectionBeforeSelection_RetriesWithoutChargingTheDelivery()
    {
        string connection = await DatabaseAsync(postgres);
        var disconnect = new DisconnectAfterFirstBegin(connection);
        var handler = new HandlerScenario();
        var services = Services(connection, handler);
        services.AddDbContext<InboxConsumer>(options => options.AddInterceptors(disconnect));
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromMilliseconds(10),
            }
        );
        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        disconnect.Armed = true;
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        using var stopObserver = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var processed = WaitAsync(async () =>
        {
            await using var read = Context(connection);
            return await read.Set<InboxRow>()
                .AnyAsync(row => row.ProcessedAt != null, stopObserver.Token);
        });
        try
        {
            await await Task.WhenAny(processed, worker.ExecuteTask!);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.True(disconnect.Disconnected);
            Assert.Single(handler.Contexts);
            await using var read = Context(connection);
            var row = await read.Set<InboxRow>().SingleAsync(Token);
            Assert.Equal(0, row.FailureCount);
            Assert.Equal(0, row.FailuresSinceRedrive);
            Assert.Equal(1, row.Revision);
            Assert.NotNull(row.ProcessedAt);
            Assert.Null(row.LastFailureCode);
        }
        finally
        {
            await stopObserver.CancelAsync();
            try
            {
                await processed;
            }
            catch (OperationCanceledException) when (stopObserver.IsCancellationRequested) { }

            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
    }

    // The step's accounting cannot be confirmed, so the worker logs it as critical, rolls back,
    // waits the failure delay and selects the same uncharged delivery again; it never faults.
    // Which faults produce an InboxFailureAccountingException is proven at step level:
    // StorageBehaviour.InboxFailure_CannotBeRecorded_KeepsBothErrorsAndChargesNothing (policy,
    // SQL, invalid decisions) and
    // FailureRecoveryTests.UnreadableDelivery_WhenAccountingFails_KeepsTheProcessingErrorAndStaysUncharged
    // (an unreadable row).
    [Fact]
    public async Task InboxWorker_WhenFailureAccountingFails_LogsCriticalAndRetriesAfterTheFailureDelay()
    {
        string connection = await DatabaseAsync(postgres);
        await SqlAsync(
            connection,
            "ALTER TABLE receiver.inbox ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
        );

        var processingFailure = new IOException("handler failed after saving");
        var handler = new HandlerScenario { OnHandle = SaveThenFail(processingFailure) };
        var logs = new RecordingLogs();
        var services = Services(connection, handler);
        logs.Install(services);
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        var failureDelay = TimeSpan.FromHours(1);
        var clock = new TimerSignallingTimeProvider();
        services.AddSingleton<TimeProvider>(clock);
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new() { IdleDelay = TimeSpan.FromMilliseconds(10), FailureDelay = failureDelay }
        );
        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        LogEntry[] critical;
        try
        {
            Assert.Equal(
                failureDelay,
                await clock.TimerStarted.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Single(await logs.CriticalAsync(1, Token));
            clock.Advance(failureDelay);
            critical = await logs.CriticalAsync(2, Token);
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.False(worker.ExecuteTask!.IsFaulted);
        foreach (var entry in critical)
        {
            var failure = Assert.IsType<InboxFailureAccountingException>(entry.Exception);
            Assert.True(entry.Names(original.MessageId));
            Assert.Equal("render", failure.SubscriptionKey);
            Assert.Equal(original.ProducerKey, failure.ProducerKey);
            Assert.Equal(original.MessageId, failure.MessageId);
            Assert.Same(processingFailure, failure.ProcessingFailure);
            Assert.Equal(
                PostgresErrorCodes.CheckViolation,
                Assert.IsType<PostgresException>(failure.AccountingFailure).SqlState
            );
        }

        // Each attempt selected the delivery in a fresh scope; none was charged.
        Assert.True(handler.Contexts.Count >= 2);
        Assert.Equal(handler.Contexts.Count, handler.Contexts.Distinct().Count());
        await using var read = Context(connection);
        Assert.Empty(await read.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Empty(await read.Set<OutboxRow>().ToArrayAsync(Token));
        var row = await read.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(0, row.Revision);
        Assert.Null(row.ProcessedAt);
        Assert.Null(row.DeadLetteredAt);
        Assert.Equal(original.MessageId, row.MessageId);
        Assert.True(JsonElement.DeepEquals(original.Payload, row.Payload));
    }

    // The step records the failure in the worker's transaction and the worker's commit then
    // fails. That is an ordinary attempt exception, logged as an error and retried after the
    // failure delay: a rejected commit leaves the delivery uncharged, so its handler runs again;
    // a lost response committed the failure, whose retry delay holds the delivery back.
    [Theory]
    [InlineData("rejected")]
    [InlineData("lost")]
    public async Task InboxWorker_WhenCommittingARecordedFailureFails_LogsAnErrorAndKeepsRunning(
        string commit
    )
    {
        string connection = await DatabaseAsync(postgres);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var handler = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                await database.SaveChangesAsync(token);
                if (Interlocked.Increment(ref calls) == 2)
                    second.TrySetResult();
                throw new IOException("handler failed after saving");
            },
        };
        var lostCommit = new LoseCommitResponse();
        var logs = new RecordingLogs();
        var services = Services(connection, handler);
        logs.Install(services);
        services.AddDbContext<InboxConsumer>(options => options.AddInterceptors(lostCommit));
        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new()
            {
                IdleDelay = TimeSpan.FromMilliseconds(10),
                FailureDelay = TimeSpan.FromMilliseconds(10),
            }
        );
        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        if (commit == "rejected")
            await SqlAsync(
                connection,
                """
                CREATE FUNCTION receiver.reject_accounting_commit() RETURNS trigger
                    LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'accounting commit rejected'; END; $$;
                CREATE CONSTRAINT TRIGGER reject_accounting_commit AFTER UPDATE ON receiver.inbox
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    EXECUTE FUNCTION receiver.reject_accounting_commit();
                """
            );
        else
            lostCommit.Armed = true;

        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        LogEntry failed;
        try
        {
            if (commit == "rejected")
                await second.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

            await WaitAsync(() => Task.FromResult(WorkerErrors(logs).Length > 0));
            failed = WorkerErrors(logs)[0];
            Assert.False(worker.ExecuteTask!.IsCompleted);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.False(worker.ExecuteTask!.IsFaulted);
        if (commit == "rejected")
            Assert.Equal(
                PostgresErrorCodes.RaiseException,
                Assert.IsType<PostgresException>(failed.Exception).SqlState
            );
        else
            Assert.Same(lostCommit.Failure, failed.Exception);

        Assert.Equal("render", failed.Values["SubscriptionKey"]);
        Assert.Empty(logs.Critical());
        if (commit == "rejected")
            Assert.True(handler.Contexts.Count >= 2);
        else
            Assert.Single(handler.Contexts);

        // A rejected commit wrote nothing; a lost response wrote the failure and nothing else.
        await using var read = Context(connection);
        Assert.Empty(await read.Set<HandledItem>().ToArrayAsync(Token));
        var row = await read.Set<InboxRow>().SingleAsync(Token);
        int durable = commit == "rejected" ? 0 : 1;
        Assert.Equal(durable, row.FailureCount);
        Assert.Equal(durable, row.Revision);
        Assert.Null(row.ProcessedAt);
        Assert.Null(row.DeadLetteredAt);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InboxFailure_CancelledWhileBeingRecorded_IsStillRecorded(
        bool worker,
        bool unreadable
    )
    {
        string connection = await DatabaseAsync(postgres);
        var processingFailure = new IOException("handler failed");
        var handler = new HandlerScenario { OnHandle = (_, _, _) => throw processingFailure };
        var accounting = new BlockingAccounting();
        var services = Services(connection, handler);
        services.AddDbContext<InboxConsumer>(options => options.AddInterceptors(accounting));
        if (worker)
        {
            services.AddScoped<
                IInboxTransactionSource<InboxConsumer>,
                EfInboxTransactionSource<InboxConsumer>
            >();
            services.AddInboxWorker<InboxConsumer>(
                "render",
                new()
                {
                    IdleDelay = TimeSpan.FromMilliseconds(10),
                    FailureDelay = TimeSpan.FromMilliseconds(10),
                }
            );
        }
        else
        {
            Assert.DoesNotContain(services, service =>
                service.ServiceType == typeof(IHostedService)
            );
        }

        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        if (unreadable)
            await SqlAsync(connection, "UPDATE receiver.inbox SET correlation_id = ''");
        accounting.Armed = true;
        try
        {
            if (worker)
            {
                var hosted = Assert.IsAssignableFrom<BackgroundService>(
                    Assert.Single(provider.GetServices<IHostedService>())
                );
                await hosted.StartAsync(Token);
                try
                {
                    await accounting.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                    var stop = hosted.StopAsync(Token);
                    accounting.Release.SetResult();
                    await stop.WaitAsync(TimeSpan.FromSeconds(10), Token);
                }
                finally
                {
                    accounting.Release.TrySetResult();
                    await hosted.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
                }

                Assert.False(hosted.ExecuteTask!.IsFaulted);
            }
            else
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
                var attempt = ProcessAsync(provider, cancellation.Token);
                await accounting.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
                await cancellation.CancelAsync();
                accounting.Release.SetResult();
                Assert.Equal(
                    InboxProcessingResult.FailureRecorded,
                    await attempt.WaitAsync(TimeSpan.FromSeconds(10), Token)
                );
            }
        }
        finally
        {
            accounting.Release.TrySetResult();
        }

        if (unreadable)
            Assert.Empty(handler.Contexts);
        else
            Assert.Single(handler.Contexts);
        await using var read = Context(connection);
        var row = await read.Set<InboxRow>().SingleAsync(Token);
        Assert.Equal(1, row.FailureCount);
        Assert.Equal(1, row.Revision);
        Assert.Null(row.ProcessedAt);
        Assert.Equal(unreadable, row.DeadLetteredAt is not null);
    }

    [Fact]
    public async Task ProcessingStep_CancelledAfterTheHandlersSave_StillCompletesAndCommits()
    {
        string connection = await DatabaseAsync(postgres);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new HandlerScenario
        {
            OnHandle = (database, message, _) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                // The handler's effects are saved in the step's transaction before the
                // token cancels; completion and commit no longer observe it.
                database.SavedChanges += (_, _) => cancellation.Cancel();
                return Task.CompletedTask;
            },
        };
        await using var provider = Provider(connection, handler);
        var original = Message();
        await ReceiveAsync(provider, original);

        Assert.Equal(
            InboxProcessingResult.Processed,
            await ProcessAsync(provider, cancellation.Token)
        );

        Assert.True(cancellation.IsCancellationRequested);
        await using var read = Context(connection);
        Assert.Equal(7, (await read.Set<HandledItem>().SingleAsync(Token)).Value);
        Assert.NotNull((await read.Set<InboxRow>().SingleAsync(Token)).ProcessedAt);
    }

    // A lost connection during one module's attempt, under the host's default StopHost: the
    // worker logs it, retries the same delivery uncharged on a new connection, and another
    // module's worker on another database keeps processing throughout.
    [Fact]
    public async Task InboxWorker_LosingItsConnectionMidAttempt_RetriesUnchargedWhileTheOtherWorkerRuns()
    {
        string connection = await DatabaseAsync(postgres);
        string reports = await DatabaseAsync(postgres);
        int calls = 0;
        var handler = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                if (Interlocked.Increment(ref calls) != 1)
                    return;

                // The base class's save then runs on the terminated connection.
                int processId = ((NpgsqlConnection)database.Database.GetDbConnection()).ProcessID;
                await using var supervisor = new NpgsqlConnection(connection);
                await supervisor.OpenAsync(token);
                await using var terminate = new NpgsqlCommand(
                    "SELECT pg_terminate_backend(@pid, 10000)",
                    supervisor
                );
                terminate.Parameters.AddWithValue("pid", processId);
                Assert.Equal(true, await terminate.ExecuteScalarAsync(token));
            },
        };
        var builder = Host.CreateApplicationBuilder();
        builder.Services.Configure<HostOptions>(options =>
            options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost
        );
        foreach (var service in Services(connection, handler))
            builder.Services.Add(service);

        var polling = new WorkerPollingOptions
        {
            IdleDelay = TimeSpan.FromMilliseconds(10),
            FailureDelay = TimeSpan.FromMilliseconds(100),
        };
        builder.Services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        builder.Services.AddInboxWorker<InboxConsumer>("render", polling);
        builder.Services.AddDbContext<ReportsConsumer>(options => options.UseNpgsql(reports));
        builder.Services.AddPostgresInbox<ReportsConsumer>(Inbox);
        builder.Services.AddPostgresInboxProcessor<ReportsConsumer>(
            Inbox,
            new(TimeSpan.FromSeconds(10))
        );
        builder.Services.AddInboxHandler<ReportsConsumer, ReportsHandler>("reports");
        builder.Services.AddScoped<
            IInboxTransactionSource<ReportsConsumer>,
            EfInboxTransactionSource<ReportsConsumer>
        >();
        builder.Services.AddInboxWorker<ReportsConsumer>("reports", polling);
        var logs = new RecordingLogs();
        logs.Install(builder.Services);
        using var host = builder.Build();
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = host
            .Services.GetRequiredService<IHostApplicationLifetime>()
            .ApplicationStopping.Register(() => stopping.TrySetResult());
        var original = Message();
        await ReceiveIntoAsync<InboxConsumer>(host.Services, "render", original);
        await ReceiveIntoAsync<ReportsConsumer>(host.Services, "reports", Message());
        BackgroundService[] workers =
        [
            .. host.Services.GetServices<IHostedService>().OfType<BackgroundService>(),
        ];
        Assert.Equal(2, workers.Length);
        await host.StartAsync(Token);
        LogEntry critical;
        try
        {
            critical = Assert.Single(await logs.CriticalAsync(1, Token));
            // The other module's delivery received after the fault is processed too.
            await ReceiveIntoAsync<ReportsConsumer>(host.Services, "reports", Message());
            await WaitAsync(async () =>
                await ProcessedAsync(connection) == 1 && await ProcessedAsync(reports) == 2
            );
            Assert.False(stopping.Task.IsCompleted);
            Assert.All(workers, worker => Assert.False(worker.ExecuteTask!.IsCompleted));
        }
        finally
        {
            await host.StopAsync(Token);
        }

        Assert.All(workers, worker => Assert.False(worker.ExecuteTask!.IsFaulted));
        var failure = Assert.IsType<InboxFailureAccountingException>(critical.Exception);
        Assert.Equal(original.MessageId, failure.MessageId);
        Assert.IsAssignableFrom<NpgsqlException>(failure.ProcessingFailure);
        Assert.Single(logs.Critical());
        Assert.Equal(2, calls);
        Assert.Equal(2, handler.Contexts.Distinct().Count());
        await using var read = Context(connection);
        Assert.Single(await read.Set<HandledItem>().ToArrayAsync(Token));
        var row = await read.Set<InboxRow>().SingleAsync(Token);
        Assert.NotNull(row.ProcessedAt);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(1, row.Revision);
    }

    private static LogEntry[] WorkerErrors(RecordingLogs logs) =>
        [
            .. logs.Entries.Where(entry =>
                entry.Level == LogLevel.Error
                && entry.Category.StartsWith(
                    "Gloaming.Messaging.Hosting.",
                    StringComparison.Ordinal
                )
            ),
        ];

    private static async Task ReceiveIntoAsync<TContext>(
        IServiceProvider services,
        string subscription,
        IncomingMessage message
    )
        where TContext : DbContext
    {
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        Assert.Equal(
            InboxReceiveResult.Queued,
            await scope
                .ServiceProvider.GetRequiredService<IInbox<TContext>>()
                .ReceiveAsync(transaction.GetDbTransaction(), subscription, message, Token)
        );
        await transaction.CommitAsync(Token);
    }

    private static async Task<long> ProcessedAsync(string connection)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM receiver.inbox WHERE processed_at IS NOT NULL",
            database
        );
        return (long)(await command.ExecuteScalarAsync(Token))!;
    }

    // Advancing before the delay's timer exists would leave it waiting.
    private sealed class TimerSignallingTimeProvider : FakeTimeProvider
    {
        private readonly TaskCompletionSource<TimeSpan> started = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        // The due time of the first timer.
        public Task<TimeSpan> TimerStarted => started.Task;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period
        )
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            started.TrySetResult(dueTime);
            return timer;
        }
    }

    // A second module's store, with its own inbox on its own database.
    public sealed class ReportsConsumer(DbContextOptions<ReportsConsumer> options)
        : DbContext(options);

    public sealed class ReportsHandler : IInboxHandler<ReportsConsumer>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class DisconnectAfterFirstBegin(string database) : DbTransactionInterceptor
    {
        private int calls;

        // Intake begins its own transaction through the same context type.
        internal bool Armed { get; set; }

        internal bool Disconnected { get; private set; }

        // The next statement locks and reads the delivery in one round trip.
        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            if (!Armed || Interlocked.Increment(ref calls) != 1)
                return result;

            int processId = ((NpgsqlConnection)connection).ProcessID;
            await using var supervisor = new NpgsqlConnection(database);
            await supervisor.OpenAsync(cancellationToken);
            await using var disconnect = new NpgsqlCommand(
                "SELECT pg_terminate_backend(@pid, 5000)",
                supervisor
            );
            disconnect.Parameters.AddWithValue("pid", processId);
            Disconnected = (bool)(await disconnect.ExecuteScalarAsync(cancellationToken))!;
            return result;
        }
    }

    // Lets the commit reach the server, then fails as if its response were lost.
    private sealed class LoseCommitResponse : DbTransactionInterceptor
    {
        // Intake commits its own transaction through the same context type.
        internal bool Armed { get; set; }

        internal Exception Failure { get; } = new IOException("commit response lost");

        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default
        ) => Armed ? Task.FromException(Failure) : Task.CompletedTask;
    }

    // Holds the first accounting step: savepoint rollback after a handler failure, or the commit
    // after an unreadable row, which has no local work to roll back.
    private sealed class BlockingAccounting : DbTransactionInterceptor
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Intake commits its own transaction through the same context type.
        internal bool Armed { get; set; }

        public override async ValueTask<InterceptionResult> RollingBackToSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            await HoldAsync(cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            await HoldAsync(cancellationToken);
            return result;
        }

        private async Task HoldAsync(CancellationToken cancellationToken)
        {
            if (!Armed)
                return;

            Entered.TrySetResult();
            // Hold accounting until the test has cancelled; a cancellable wait would return early.
            await Release.Task.WaitAsync(cancellationToken);
        }
    }
}
