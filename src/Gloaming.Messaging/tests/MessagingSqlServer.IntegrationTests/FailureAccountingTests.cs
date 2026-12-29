using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// What SQL Server's transaction-ending errors and date arithmetic do to a recorded failure.
public sealed class FailureAccountingTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // Documented limit: an error that SQL Server ends the whole transaction for leaves no savepoint,
    // so the failure is not charged and the delivery stays pending for the next step.
    [Fact]
    public async Task ProcessingStep_WhenAHandlerErrorEndsTheTransaction_LeavesDeliveryPendingAndUncharged()
    {
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(Incoming()));

        await using (var step = await Harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                Harness
                    .Processor()
                    .ProcessAsync(
                        step.Transaction,
                        Subscription,
                        new AbortingHandler(),
                        batchSize: 1,
                        Token
                    )
            );
            Assert.IsType<SqlException>(failure.ProcessingFailure);
        }

        Assert.Equal(
            1,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0"
            )
        );
        Assert.Equal(0, await CountAsync("billing.invoices"));
    }

    // The same in the middle of a batch, for an error under XACT_ABORT and for a deadlock victim.
    // The whole batch is gone with the transaction, so the caller gets the name of the one delivery
    // that ended it, and no delivery is charged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessingStep_WhoseHandlerErrorEndsTheTransaction_NamesItsDeliveryAndChargesNone(
        bool deadlock
    )
    {
        for (int index = 0; index < 3; index++)
            await ReceiveAsync(Incoming());

        await using var other = await Harness.BeginAsync();
        List<Guid> called = [];
        Task? waiting = null;
        var handler = new InvoiceHandler<Billing>(Harness)
        {
            AfterWrite = async (delivery, token) =>
            {
                called.Add(delivery.Message.MessageId);
                if (called.Count == 1)
                    return;

                if (!deadlock)
                {
                    await new AbortingHandler().HandleAsync(delivery, token);
                    return;
                }

                // The other transaction holds a new row and waits for this batch's first invoice.
                var contested = Guid.NewGuid();
                await InsertAsync(other.Transaction, contested);
                await RunAsync(delivery.Transaction, "SET DEADLOCK_PRIORITY LOW");
                waiting = InsertAsync(other.Transaction, called[0]);
                await Harness.WaitForBlockedSessionAsync();
                await InsertAsync(delivery.Transaction, contested);
            },
        };

        try
        {
            await using (var batch = await Harness.BeginAsync())
            {
                var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                    Harness
                        .Processor()
                        .ProcessAsync(batch.Transaction, Subscription, handler, 10, Token)
                        .WaitAsync(TimeSpan.FromSeconds(60), Token)
                );
                Assert.Equal(called[1], failure.MessageId);
                var error = Assert.IsType<SqlException>(failure.ProcessingFailure);
                Assert.Equal(deadlock ? 1205 : 2627, error.Number);
            }
        }
        finally
        {
            // The end of the batch ends the wait, and its session can't be closed before that.
            await (waiting ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.Equal(2, called.Count);
        await other.RollbackAsync();
        Assert.Equal(
            3,
            await CountAsync(
                "billing.inbox",
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0"
            )
        );
        Assert.Equal(0, await CountAsync("billing.invoices"));

        Task InsertAsync(DbTransaction transaction, Guid id) =>
            RunAsync(transaction, $"INSERT INTO billing.invoices (id) VALUES ('{id}')");
    }

    // DATEADD takes an int, so a delay is added in parts: whole days, milliseconds and the
    // remaining ticks each reach the stored time.
    [Fact]
    public async Task RetryDelay_DaysToTicks_IsAddedExactly()
    {
        var delayed = Message();
        await EnqueueAsync(delayed);
        var delay = new TimeSpan(1, 2, 3, 4, 567) + TimeSpan.FromTicks(89);
        await Harness
            .Dispatcher(
                new RecordingPublisher { Failing = true },
                new OutboxPolicy<Billing>(_ => new FailureDecision.RetryAfter(
                    delay,
                    "billing.later"
                ))
            )
            .DispatchAsync(await Harness.OpenAsync(), 1, Token);

        Assert.Equal(
            delay,
            await ScalarAsync<DateTimeOffset>(
                "SELECT available_at FROM billing.[outbox]]messages] WHERE message_id = @id",
                delayed.MessageId
            )
                - await ScalarAsync<DateTimeOffset>(
                    "SELECT last_failed_at FROM billing.[outbox]]messages] WHERE message_id = @id",
                    delayed.MessageId
                )
        );
    }

    private static async Task RunAsync(DbTransaction transaction, string sql)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    // Writes, then fails with XACT_ABORT ON, which makes SQL Server roll back the whole
    // transaction for the error instead of only the statement.
    private sealed class AbortingHandler : IInboxHandler<Billing>
    {
        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            await using var command = delivery.Transaction.Connection!.CreateCommand();
            command.Transaction = delivery.Transaction;
            command.CommandText = """
                SET XACT_ABORT ON;
                INSERT INTO billing.invoices (id) VALUES ('00000000-0000-0000-0000-000000000001');
                INSERT INTO billing.invoices (id) VALUES ('00000000-0000-0000-0000-000000000001');
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
