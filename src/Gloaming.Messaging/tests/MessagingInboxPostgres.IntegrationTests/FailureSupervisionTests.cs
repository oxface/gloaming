using System.Data.Common;
using System.Text.Json;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Hosting;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static Gloaming.Messaging.InboxPostgres.IntegrationTests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.IntegrationTests;

public sealed class FailureSupervisionTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task LostConnectionBeforeEnvelopeReadRetriesWithoutChargingDelivery()
    {
        string connection = await DatabaseAsync(postgres);
        var disconnect = new DisconnectAfterFirstSavepoint(connection);
        var handler = new HandlerScenario();
        var services = Services(connection, handler);
        services.AddDbContext<InboxConsumer>(options => options.AddInterceptors(disconnect));
        services.AddInboxWorker<InboxConsumer>(
            "render",
            new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
        );
        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        var worker = Assert.IsAssignableFrom<BackgroundService>(
            Assert.Single(provider.GetServices<IHostedService>())
        );
        await worker.StartAsync(Token);
        using var stopObserver = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var processed = WaitAsync(async () =>
        {
            await using var read = Context(connection);
            return await read.Set<InboxMessageRecord>()
                .AnyAsync(row => row.ProcessedAt != null, stopObserver.Token);
        });
        try
        {
            await await Task.WhenAny(processed, worker.ExecuteTask!);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.True(disconnect.Disconnected);
            Assert.Single(handler.Contexts);
            await using var read = Context(connection);
            var row = await read.Set<InboxMessageRecord>().SingleAsync(Token);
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
                new EfOutbox<InboxConsumer>(database).Enqueue(
                    OutgoingMessage.FromPayload(
                        Guid.NewGuid(),
                        "replies",
                        "handled",
                        1,
                        new { message.MessageId },
                        new JsonSerializerOptions()
                    )
                );
                await database.SaveChangesAsync(token);
                throw processingFailure;
            },
        };
        var services = Services(connection, handler);
        if (fault == "policy")
            services.AddInboxFailurePolicy<InboxConsumer, ThrowingPolicy>("render");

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
        Assert.Empty(await read.Set<OutboxMessageRecord>().ToArrayAsync(Token));
        var row = await read.Set<InboxMessageRecord>().SingleAsync(Token);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(0, row.Revision);
        Assert.Null(row.ProcessedAt);
        Assert.Null(row.DeadLetteredAt);
        Assert.Equal(original.MessageId, row.MessageId);
        Assert.True(JsonElement.DeepEquals(original.Payload, row.Payload));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CancellationDuringAccountingPreservesCallerErrorsAndLetsWorkerStop(
        bool worker,
        bool unreadable
    )
    {
        string connection = await DatabaseAsync(postgres);
        var processingFailure = new IOException("handler failed");
        var handler = new HandlerScenario { OnHandle = (_, _, _) => throw processingFailure };
        var rollback = new BlockingRollback();
        var services = Services(connection, handler);
        services.AddDbContext<InboxConsumer>(options => options.AddInterceptors(rollback));
        if (worker)
            services.AddInboxWorker<InboxConsumer>(
                "render",
                new(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10))
            );

        await using var provider = services.BuildServiceProvider();
        var original = Message();
        await ReceiveAsync(provider, original);
        if (unreadable)
            await SqlAsync(connection, "UPDATE receiver.inbox SET correlation_id = ''");
        if (worker)
        {
            var hosted = Assert.IsAssignableFrom<BackgroundService>(
                Assert.Single(provider.GetServices<IHostedService>())
            );
            await hosted.StartAsync(Token);
            try
            {
                await rollback.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }
            finally
            {
                await hosted.StopAsync(Token).WaitAsync(TimeSpan.FromSeconds(10), Token);
            }

            Assert.True(hosted.ExecuteTask!.IsCompletedSuccessfully);
        }
        else
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var attempt = ProcessAsync(provider, cancellation.Token);
            try
            {
                await rollback.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }
            finally
            {
                await cancellation.CancelAsync();
            }

            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                attempt.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            if (unreadable)
                Assert.IsType<ArgumentException>(failure.ProcessingFailure);
            else
                Assert.Same(processingFailure, failure.ProcessingFailure);
            Assert.IsAssignableFrom<OperationCanceledException>(failure.AccountingFailure);
            Assert.Equal(original.MessageId, failure.MessageId);
        }

        if (unreadable)
            Assert.Empty(handler.Contexts);
        else
            Assert.Single(handler.Contexts);
        await using var read = Context(connection);
        var row = await read.Set<InboxMessageRecord>().SingleAsync(Token);
        Assert.Equal(0, row.FailureCount);
        Assert.Equal(0, row.Revision);
        Assert.Null(row.ProcessedAt);
    }

    public sealed class ThrowingPolicy : IInboxFailurePolicy<InboxConsumer>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            throw new InvalidOperationException("classification failed");
    }

    private sealed class DisconnectAfterFirstSavepoint(string connection) : DbTransactionInterceptor
    {
        private int calls;

        internal bool Disconnected { get; private set; }

        public override async Task CreatedSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (Interlocked.Increment(ref calls) != 1)
                return;

            int processId = ((NpgsqlConnection)transaction.Connection!).ProcessID;
            await using var supervisor = new NpgsqlConnection(connection);
            await supervisor.OpenAsync(cancellationToken);
            await using var disconnect = new NpgsqlCommand(
                "SELECT pg_terminate_backend(@pid, 5000)",
                supervisor
            );
            disconnect.Parameters.AddWithValue("pid", processId);
            Disconnected = (bool)(await disconnect.ExecuteScalarAsync(cancellationToken))!;
        }
    }

    private sealed class BlockingRollback : DbTransactionInterceptor
    {
        internal TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> RollingBackToSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return result;
        }
    }
}
