using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// What the stores do when the transaction they are handed is not the caller's one open transaction: it
// ended before the operation, the handler ended or replaced it, or another one is open around it.
public abstract class TransactionBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // A write on the connection of a committed transaction would commit on its own. SqlClient and
    // Microsoft.Data.Sqlite clear that connection, and the operation refuses it; Npgsql keeps it
    // and refuses the transaction itself.
    [Fact]
    public async Task StorageOperations_AfterTheirTransactionEnded_AreRefusedWithoutAWrite()
    {
        await using var harness = await HarnessAsync();
        await using var ended = await harness.BeginAsync();
        await ended.CommitAsync();

        await AssertRefusedAsync(harness, ended.Transaction);
    }

    // Closing its connection ends the caller's transaction, and every driver then clears the
    // transaction's connection. The operation itself refuses that, and says which one it was.
    [Fact]
    public async Task StorageOperations_AfterTheirConnectionClosed_AreRefusedByName()
    {
        await using var harness = await HarnessAsync();
        await using var ended = await harness.BeginAsync();
        await ended.Transaction.Connection!.CloseAsync();

        var (enqueue, intake) = await AssertRefusedAsync(harness, ended.Transaction);

        Assert.Contains("Enqueue", enqueue.Message, StringComparison.Ordinal);
        Assert.Contains("Inbox intake", intake.Message, StringComparison.Ordinal);
    }

    // The savepoint ends with the handler's transaction, so the failure cannot be charged; what the
    // handler committed itself stays committed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessingStep_HandlerEndsTheTransaction_LeavesDeliveryPendingAndUncharged(
        bool commits
    )
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (delivery, token) =>
                commits
                    ? delivery.Transaction.CommitAsync(token)
                    : delivery.Transaction.RollbackAsync(token),
        };
        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        batchSize: 1,
                        Token
                    )
            );
            Assert.Equal(message.MessageId, failure.MessageId);
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(commits ? 1L : 0L, await CountAsync(harness, harness.InvoiceTable));
    }

    // Npgsql and Microsoft.Data.Sqlite can leave the old transaction object looking live once
    // another transaction begins on its connection; the step's savepoint is gone all the same.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ProcessingStep_HandlerBeginsAnotherTransaction_LeavesDeliveryPendingAndUncharged(
        bool commits,
        bool asSql
    )
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (delivery, token) =>
            {
                if (asSql)
                {
                    await using var command = delivery.Transaction.Connection!.CreateCommand();
                    command.Transaction = delivery.Transaction;
                    command.CommandText = (commits ? "COMMIT" : "ROLLBACK") + "; BEGIN TRANSACTION";
                    await command.ExecuteNonQueryAsync(token);
                    return;
                }

                var connection = delivery.Transaction.Connection!;
                if (commits)
                    await delivery.Transaction.CommitAsync(token);
                else
                    await delivery.Transaction.RollbackAsync(token);
                await connection.BeginTransactionAsync(token);
            },
        };
        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        batchSize: 1,
                        Token
                    )
            );
            Assert.Equal(message.MessageId, failure.MessageId);
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(commits ? 1L : 0L, await CountAsync(harness, harness.InvoiceTable));
    }

    // Where the dispatcher's own transactions nested inside the caller's, a message would be
    // published while its claim and completion could still roll back.
    [Fact]
    public async Task OutboxDispatch_InsideATransactionBegunAsText_IsRejectedAndKeepsTheCallersWork()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        var publisher = new RecordingPublisher();
        var connection = await harness.DispatchConnectionAsync();
        await RunAsync("BEGIN TRANSACTION");
        await RunAsync($"UPDATE {harness.OutboxTable} SET correlation_id = 'caller'");

        await Assert.ThrowsAsync(harness.TextualTransactionRefusal, () =>
            harness.Dispatcher(publisher).DispatchAsync(connection, 1, Token)
        );

        await RunAsync("COMMIT");
        Assert.Empty(publisher.Messages);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "correlation_id = 'caller' AND attempts = 0 AND lease_token IS NULL AND dispatched_at IS NULL"
            )
        );

        async Task RunAsync(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(Token);
        }
    }

    // The caller's transaction is explicit: beside an ambient one, no operation runs.
    [Fact]
    public async Task StorageOperations_BesideAnAmbientTransaction_AreRejected()
    {
        await using var harness = await HarnessAsync();
        var connection = await harness.DispatchConnectionAsync();
        var cutoff = (await harness.DatabaseNowAsync()).AddMinutes(-1);
        await using var owned = await harness.BeginAsync();
        var tx = owned.Transaction;
        var id = Guid.NewGuid();
        var outbox = harness.OutboxDeadLetters;
        var inbox = harness.InboxDeadLetters;
        var handler = new RecordingHandler<TStore>();
        using (
            var ambient = new System.Transactions.TransactionScope(
                System.Transactions.TransactionScopeAsyncFlowOption.Enabled
            )
        )
            foreach (
                var operation in new Func<Task>[]
                {
                    () => harness.Outbox.EnqueueAsync(tx, Message(), Token),
                    () =>
                        harness
                            .Dispatcher(new RecordingPublisher())
                            .DispatchAsync(connection, 1, Token),
                    () => harness.BacklogAsync(tx, Route),
                    () => harness.DeleteCompletedAsync(tx, Route, cutoff),
                    () => outbox.ListAsync(tx, Route, new(), Token),
                    () => outbox.GetAsync(tx, Route, id, Token),
                    () => outbox.RedriveAsync(tx, Route, id, 1, Token),
                    () => outbox.DiscardAsync(tx, Route, id, 1, Token),
                    () => harness.Inbox.ReceiveAsync(tx, Subscription, Incoming(), Token),
                    () =>
                        harness
                            .Processor()
                            .ProcessAsync(tx, Subscription, handler, batchSize: 1, Token),
                    () => harness.InboxBacklogAsync(tx),
                    () => harness.DeleteProcessedAsync(tx, Subscription, Producer, cutoff),
                    () => inbox.ListAsync(tx, Subscription, Producer, new(), Token),
                    () => inbox.GetAsync(tx, Subscription, Producer, id, Token),
                    () => inbox.RedriveAsync(tx, Subscription, Producer, id, id, 1, Token),
                    () => inbox.DiscardAsync(tx, Subscription, Producer, id, id, 1, Token),
                }
            )
                await Assert.ThrowsAsync<InvalidOperationException>(operation);

        await owned.CommitAsync();
        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
    }

    private static async Task<(
        InvalidOperationException Enqueue,
        InvalidOperationException Intake
    )> AssertRefusedAsync(StorageHarness<TStore> harness, DbTransaction ended)
    {
        var enqueue = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Outbox.EnqueueAsync(ended, Message(), Token)
        );
        var intake = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            harness.Inbox.ReceiveAsync(ended, Subscription, Incoming(), Token)
        );

        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
        return (enqueue, intake);
    }
}
