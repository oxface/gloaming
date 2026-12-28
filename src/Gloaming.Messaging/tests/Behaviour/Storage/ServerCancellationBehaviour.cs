using System.Data.Common;
using System.Diagnostics;

namespace Gloaming.Messaging.StorageBehaviour;

// The shared cancellations on a server, which shows from another session that a statement waits.
// The handler's and the publisher's own statements wait for the table that another writer holds;
// beside a handler or publisher on a single-writer database there is no such writer.
public abstract class ServerCancellationBehaviour<TStore> : CancellationBehaviour<TStore>
{
    protected abstract Task<ServerStorageHarness<TStore>> ServerHarnessAsync();

    protected sealed override async Task<StorageHarness<TStore>> HarnessAsync() =>
        await ServerHarnessAsync();

    // A statement that takes the whole table for its transaction, so that every other statement on
    // the table waits.
    protected abstract string LockTableSql(string table);

    protected sealed override async Task<IAsyncDisposable> HoldTableAsync(
        StorageHarness<TStore> harness,
        DbConnection waiter,
        string table
    ) => await LockTableAsync(harness, table);

    protected sealed override Task CancelOnceItWaitsAsync(
        StorageHarness<TStore> harness,
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    ) => CancelOnceItWaitsAsync((ServerStorageHarness<TStore>)harness, operation, caller);

    // The handler's own statement waits, so the driver's exception comes out of consumer code.
    [Fact]
    public async Task InboxHandler_CancelledWhileItsStatementWaits_IsNotChargedAsAFailure()
    {
        await using var harness = await ServerHarnessAsync();
        await ReadAsync(harness, transaction =>
            harness.Inbox.ReceiveAsync(transaction, Subscription, Incoming(), Token)
        );

        await AssertCancelledWhileWaitingAsync(harness, caller =>
            StepAsync(harness, harness.Processor(), new CountingHandler(harness), caller)
        );

        await AssertDeliveryUnchargedAsync(harness);
    }

    // The same for a publisher that uses the database. Its statement gets the dispatcher's own
    // token, which ends with the caller's; the exception carries the caller's.
    [Fact]
    public async Task Publisher_CancelledWhileItsStatementWaits_IsNotChargedAsAFailure()
    {
        await using var harness = await ServerHarnessAsync();
        await EnqueueCommittedAsync(harness, Message());

        await AssertCancelledWhileWaitingAsync(harness, async caller =>
            await harness
                .Dispatcher(new CountingPublisher(harness))
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), caller)
        );

        await AssertMessageUnchargedAsync(harness);
    }

    // While another session holds the invoices table.
    private async Task AssertCancelledWhileWaitingAsync(
        ServerStorageHarness<TStore> harness,
        Func<CancellationToken, Task> operation
    )
    {
        await using var holder = await LockTableAsync(harness, harness.InvoiceTable);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelOnceItWaitsAsync(harness, () => operation(caller.Token), caller)
        );
        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    private async Task<StorageTransaction> LockTableAsync(
        StorageHarness<TStore> harness,
        string table
    )
    {
        var holder = await harness.BeginAsync();
        await using var hold = holder.Transaction.Connection!.CreateCommand();
        hold.Transaction = holder.Transaction;
        hold.CommandText = LockTableSql(table);
        await hold.ExecuteNonQueryAsync(Token);
        return holder;
    }

    private static async Task CancelOnceItWaitsAsync(
        ServerStorageHarness<TStore> harness,
        Func<Task> operation,
        CancellationTokenSource caller
    )
    {
        var waiting = operation();
        await harness.WaitForBlockedSessionAsync();
        await caller.CancelAsync();
        var sinceCancelled = Stopwatch.StartNew();
        try
        {
            await waiting;
        }
        finally
        {
            // The driver's command timeout also ends this wait, after 30 seconds, and the package
            // reports that as the caller's cancellation. Only a statement that took the token ends
            // this soon.
            Assert.InRange(sinceCancelled.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        }
    }

    private static async Task CountInvoicesAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string table,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private sealed class CountingHandler(StorageHarness<TStore> harness) : IInboxHandler<TStore>
    {
        public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            CountInvoicesAsync(
                delivery.Transaction.Connection!,
                delivery.Transaction,
                harness.InvoiceTable,
                cancellationToken
            );
    }

    private sealed class CountingPublisher(StorageHarness<TStore> harness) : IMessagePublisher
    {
        public async Task PublishAsync(
            OutgoingMessage message,
            CancellationToken cancellationToken
        ) =>
            await CountInvoicesAsync(
                await harness.DispatchConnectionAsync(),
                null,
                harness.InvoiceTable,
                cancellationToken
            );
    }
}
