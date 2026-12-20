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
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class FailureSupervisionTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task LostConnectionBeforeSelectionRetriesWithoutChargingDelivery()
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
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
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

    [Theory]
    [InlineData("policy")]
    [InlineData("sql")]
    [InlineData("materialization")]
    public async Task AccountingFaultEndsWorkerAfterOneAttemptAndRollsBackExecutedEffects(
        string fault
    )
    {
        string connection = await DatabaseAsync(postgres);
        if (fault is "sql" or "materialization")
            await SqlAsync(
                connection,
                "ALTER TABLE receiver.inbox ADD CONSTRAINT reject_accounting CHECK (failure_count = 0)"
            );

        var processingFailure = new IOException("handler failed after saving");
        var handler = new HandlerScenario
        {
            OnHandle = async (database, message, token) =>
            {
                database.Add(new HandledItem { Id = message.MessageId, Value = 7 });
                await new PostgresOutbox<InboxConsumer>(Outbox).EnqueueAsync(
                    database.Database.CurrentTransaction!.GetDbTransaction(),
                    OutgoingMessage.FromPayload(
                        Guid.NewGuid(),
                        "replies",
                        "handled",
                        1,
                        new { message.MessageId },
                        new JsonSerializerOptions()
                    ),
                    token
                );
                await database.SaveChangesAsync(token);
                throw processingFailure;
            },
        };
        var services = Services(connection, handler);
        if (fault == "policy")
            services.AddInboxFailurePolicy<InboxConsumer, ThrowingPolicy>();

        services.AddScoped<
            IInboxTransactionSource<InboxConsumer>,
            EfInboxTransactionSource<InboxConsumer>
        >();
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
        );
        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        if (fault == "materialization")
            await SqlAsync(connection, "UPDATE receiver.inbox SET correlation_id = ''");
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        try
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Equal("render", failure.SubscriptionKey);
            Assert.Equal(original.ProducerKey, failure.ProducerKey);
            Assert.Equal(original.MessageId, failure.MessageId);
            if (fault == "materialization")
                Assert.IsType<ArgumentException>(failure.ProcessingFailure);
            else
                Assert.Same(processingFailure, failure.ProcessingFailure);
            if (fault is "sql" or "materialization")
                Assert.Equal(
                    PostgresErrorCodes.CheckViolation,
                    Assert.IsType<PostgresException>(failure.AccountingFailure).SqlState
                );
            else
                Assert.IsType<InvalidOperationException>(failure.AccountingFailure);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        if (fault == "materialization")
            Assert.Empty(handler.Contexts);
        else
            Assert.Single(handler.Contexts);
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

    // The step records the failure in the worker's transaction; the worker's commit then
    // fails. The worker must stop rather than run the handler again uncharged.
    [Theory]
    [InlineData("rejected")]
    [InlineData("lost")]
    public async Task RecordedFailureWhoseCommitFailsEndsWorkerWithoutRunningTheHandlerAgain(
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
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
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
        try
        {
            var ended = await Task.WhenAny(second.Task, worker.ExecuteTask!)
                .WaitAsync(TimeSpan.FromSeconds(10), Token);
            Assert.Same(worker.ExecuteTask, ended);
        }
        finally
        {
            await worker.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        var fault = worker.ExecuteTask!.Exception!.InnerException;
        if (commit == "rejected")
            Assert.Equal(
                PostgresErrorCodes.RaiseException,
                Assert.IsType<PostgresException>(fault).SqlState
            );
        else
            Assert.Same(lostCommit.Failure, fault);
        var critical = Assert.Single(logs.Alerts(), entry => entry.Level == LogLevel.Critical);
        Assert.Same(fault, critical.Exception);
        Assert.Equal("render", critical.Values["SubscriptionKey"]);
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
    public async Task CancellationDuringAccountingWaitsAndRecordsTheFailure(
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
                new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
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
    public async Task CancellationAfterTheHandlersSaveStillCompletesAndCommits()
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

    public sealed class ThrowingPolicy : IInboxFailurePolicy<InboxConsumer>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            throw new InvalidOperationException("classification failed");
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
