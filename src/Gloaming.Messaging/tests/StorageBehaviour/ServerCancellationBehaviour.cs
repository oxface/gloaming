namespace Gloaming.Messaging.StorageBehaviour;

// Cancelling a statement that already runs on the server: it waits for a lock that another session
// holds, and the token is cancelled once the server shows the wait. A single-writer database has no
// such wait.
public abstract class ServerCancellationBehaviour<TStore> : CancellationBehaviour<TStore>
{
    protected abstract Task<ServerStorageHarness<TStore>> ServerHarnessAsync();

    protected sealed override async Task<StorageHarness<TStore>> HarnessAsync() =>
        await ServerHarnessAsync();

    // A statement that takes the whole table for its transaction, so that every other statement on
    // the table waits.
    protected abstract string LockTableSql(string table);

    [Theory]
    [MemberData(nameof(CancelledOperations.All), MemberType = typeof(CancelledOperations))]
    public async Task Operation_CancelledWhileItsStatementWaits_ThrowsOperationCanceled(
        string operation
    )
    {
        await using var harness = await ServerHarnessAsync();

        var (caller, cancelled) = await CancelledWhileWaitingAsync(
            harness,
            TableOf(harness, operation),
            token => RunAsync(harness, operation, token)
        );

        Assert.Equal(caller, cancelled);
    }

    // The handler's own statement waits, so the driver's exception comes out of consumer code.
    [Fact]
    public async Task InboxHandler_CancelledWhileItsStatementWaits_IsNotChargedAsAFailure()
    {
        await using var harness = await ServerHarnessAsync();
        await ReadAsync(harness, transaction =>
            harness.Inbox.ReceiveAsync(transaction, Subscription, Incoming(), Token)
        );

        await CancelledWhileWaitingAsync(harness, harness.InvoiceTable, caller =>
            StepAsync(harness, harness.Processor(), new CountingHandler(harness), caller)
        );

        await AssertDeliveryUnchargedAsync(harness);
    }

    // The same for a publisher that uses the database.
    [Fact]
    public async Task Publisher_CancelledWhileItsStatementWaits_IsNotChargedAsAFailure()
    {
        await using var harness = await ServerHarnessAsync();
        await EnqueueCommittedAsync(harness, Message());

        await CancelledWhileWaitingAsync(harness, harness.InvoiceTable, async caller =>
            await harness
                .Dispatcher(new CountingPublisher(harness))
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), caller)
        );

        await AssertMessageUnchargedAsync(harness);
    }

    // Returns the caller's token and the one its exception carries. A publisher's carries the
    // dispatcher's own, which ends with the caller's.
    private async Task<(
        CancellationToken Caller,
        CancellationToken Cancelled
    )> CancelledWhileWaitingAsync(
        ServerStorageHarness<TStore> harness,
        string table,
        Func<CancellationToken, Task> operation
    )
    {
        await using var holder = await harness.BeginAsync();
        await using (var hold = holder.Transaction.Connection!.CreateCommand())
        {
            hold.Transaction = holder.Transaction;
            hold.CommandText = LockTableSql(table);
            await hold.ExecuteNonQueryAsync(Token);
        }

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var waiting = operation(caller.Token);
        await harness.WaitForBlockedSessionAsync();
        await caller.CancelAsync();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        return (caller.Token, cancelled.CancellationToken);
    }

    private static async Task CountInvoicesAsync(
        System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction,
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
