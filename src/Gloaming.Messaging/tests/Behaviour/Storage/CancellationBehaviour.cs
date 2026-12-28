using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// What a caller who cancelled receives when the database reports the cancelled statement as an
// ordinary failure: OperationCanceledException, and no attempt is used up.
public abstract class CancellationBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Another session holds the table until it is disposed, so that every statement of the waiter
    // that needs the table waits.
    protected abstract Task<IAsyncDisposable> HoldTableAsync(
        StorageHarness<TStore> harness,
        DbConnection waiter,
        string table
    );

    // Runs the operation on the waiter, which another session's lock keeps waiting, and cancels the
    // caller during that wait. Ends as the operation does.
    protected abstract Task CancelOnceItWaitsAsync(
        StorageHarness<TStore> harness,
        DbConnection waiter,
        Func<Task> operation,
        CancellationTokenSource caller
    );

    // SqlClient and Microsoft.Data.Sqlite throw a cancellation of their own here, without the
    // caller's token, which the packages add.
    [Fact]
    public async Task Operation_WithACancelledToken_ThrowsTheCallersCancellation()
    {
        await using var harness = await HarnessAsync();
        var processed = Incoming();
        await ReceiveCommittedAsync(harness, processed);
        await harness.SetAsync(
            harness.InboxTable,
            processed.MessageId,
            "processed_at = @at",
            DateTimeOffset.UnixEpoch.AddDays(-1)
        );
        await EnqueueCommittedAsync(harness, Message());
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        foreach (string operation in CancelledOperations.Names.Append("get"))
        {
            var thrown = await Record.ExceptionAsync(() =>
                RunAsync(harness, operation, caller.Token)
            );
            Assert.True(
                thrown is OperationCanceledException cancelled
                    && cancelled.CancellationToken == caller.Token,
                $"{operation}: {thrown?.ToString() ?? "no exception"}"
            );
        }

        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable));
        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable, "attempts = 0"));
    }

    [Theory]
    [MemberData(nameof(CancelledOperations.All), MemberType = typeof(CancelledOperations))]
    public async Task Operation_CancelledWhileItsStatementWaits_ThrowsOperationCanceled(
        string operation
    )
    {
        await using var harness = await HarnessAsync();
        await using var transaction = Dispatches(operation) ? null : await harness.BeginAsync();
        var waiter = transaction?.Transaction.Connection ?? await harness.DispatchConnectionAsync();
        await using var holder = await HoldTableAsync(harness, waiter, TableOf(harness, operation));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CancelOnceItWaitsAsync(
                harness,
                waiter,
                () =>
                    transaction is null
                        ? DispatchAsync(harness, operation, waiter, caller.Token)
                        : InTransactionAsync(
                            harness,
                            operation,
                            transaction.Transaction,
                            caller.Token
                        ),
                caller
            )
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(CancelledStatement.Shapes), MemberType = typeof(CancelledStatement))]
    public async Task InboxHandler_WhoseStatementIsCancelled_ThrowsTheCallersCancellationUncharged(
        string shape
    )
    {
        await using var harness = await HarnessAsync();
        await ReadAsync(harness, transaction =>
            harness.Inbox.ReceiveAsync(transaction, Subscription, Incoming(), Token)
        );
        var failure = CancelledStatement.Create(shape);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (_, _) =>
            {
                await caller.CancelAsync();
                throw failure;
            },
        };

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            StepAsync(harness, harness.Processor(), handler, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
        await AssertDeliveryUnchargedAsync(harness);
    }

    [Theory]
    [MemberData(nameof(CancelledStatement.Shapes), MemberType = typeof(CancelledStatement))]
    public async Task Publisher_WhoseStatementIsCancelled_ThrowsTheCallersCancellationUncharged(
        string shape
    )
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        var failure = CancelledStatement.Create(shape);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                await caller.CancelAsync();
                throw failure;
            },
        };

        var connection = await harness.DispatchConnectionAsync();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            harness.Dispatcher(publisher).DispatchNextAsync(connection, caller.Token)
        );

        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
        await AssertMessageUnchargedAsync(harness);
    }

    protected static async Task AssertDeliveryUnchargedAsync(StorageHarness<TStore> harness) =>
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 0 AND processed_at IS NULL"
            )
        );

    protected static async Task AssertMessageUnchargedAsync(StorageHarness<TStore> harness) =>
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "failure_count = 0 AND dispatched_at IS NULL"
            )
        );

    // The table the operation's first statement on it reads or writes.
    private static string TableOf(StorageHarness<TStore> harness, string operation) =>
        operation == "enqueue" || Dispatches(operation) ? harness.OutboxTable : harness.InboxTable;

    // A dispatch begins its own transactions.
    private static bool Dispatches(string operation) => operation is "dispatch" or "dispatch batch";

    // The caller commits after the operation, whether it threw or not.
    private static async Task RunAsync(
        StorageHarness<TStore> harness,
        string operation,
        CancellationToken caller
    )
    {
        if (Dispatches(operation))
        {
            await DispatchAsync(
                harness,
                operation,
                await harness.DispatchConnectionAsync(),
                caller
            );
            return;
        }

        await using var transaction = await harness.BeginAsync();
        try
        {
            await InTransactionAsync(harness, operation, transaction.Transaction, caller);
        }
        finally
        {
            await transaction.CommitAsync();
        }
    }

    private static Task DispatchAsync(
        StorageHarness<TStore> harness,
        string operation,
        DbConnection connection,
        CancellationToken caller
    )
    {
        var dispatcher = harness.Dispatcher(new RecordingPublisher());
        return operation == "dispatch"
            ? dispatcher.DispatchNextAsync(connection, caller)
            : dispatcher.DispatchBatchAsync(connection, 10, caller);
    }

    private static Task InTransactionAsync(
        StorageHarness<TStore> harness,
        string operation,
        DbTransaction transaction,
        CancellationToken caller
    ) =>
        operation switch
        {
            "enqueue" => harness.Outbox.EnqueueAsync(transaction, Message(), caller),
            "receive" => harness.Inbox.ReceiveAsync(transaction, Subscription, Incoming(), caller),
            "process" => harness
                .Processor()
                .ProcessNextAsync(
                    transaction,
                    Subscription,
                    new RecordingHandler<TStore>(),
                    caller
                ),
            "retention" => harness.DeleteProcessedAsync(
                transaction,
                Subscription,
                Producer,
                DateTimeOffset.UnixEpoch,
                caller
            ),
            "list" => harness.InboxDeadLetters.ListAsync(
                transaction,
                Subscription,
                Producer,
                new DeadLetterQuery(),
                caller
            ),
            "get" => harness.InboxDeadLetters.GetAsync(
                transaction,
                Subscription,
                Producer,
                Guid.NewGuid(),
                caller
            ),
            "redrive" => harness.InboxDeadLetters.RedriveAsync(
                transaction,
                Subscription,
                Producer,
                Guid.NewGuid(),
                Guid.NewGuid(),
                1,
                caller
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
}
