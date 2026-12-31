using System.Data;
using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// TransactionBehaviour plus the isolation level a server database's caller can choose. SQLite has no
// such level to require, so its suite derives TransactionBehaviour.
public abstract class ServerTransactionBehaviour<TStore> : TransactionBehaviour<TStore>
{
    // Operations that wait for or skip another writer's rows depend on ReadCommitted, and a backlog
    // read on its one-statement snapshot.
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task ReadCommittedDependentOperations_UnderAStricterIsolationLevel_AreRejected(
        IsolationLevel isolation
    )
    {
        await using var harness = await HarnessAsync();
        var connection = await harness.DispatchConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(isolation, Token);
        var cutoff = (await harness.DatabaseNowAsync()).AddMinutes(-1);

        await RefusedAsync(tx => harness.Inbox.ReceiveAsync(tx, Subscription, Incoming(), Token));
        await RefusedAsync(tx =>
            harness
                .Processor()
                .ProcessAsync(tx, Subscription, new RecordingHandler<TStore>(), batchSize: 1, Token)
        );
        await RefusedAsync(tx => harness.BacklogAsync(tx, Route));
        await RefusedAsync(tx => harness.InboxBacklogAsync(tx));
        await RefusedAsync(tx => harness.DeleteCompletedAsync(tx, Route, cutoff));
        await RefusedAsync(tx => harness.DeleteProcessedAsync(tx, Subscription, Producer, cutoff));

        // Enqueue keeps the caller's isolation level.
        await harness.Outbox.EnqueueAsync(transaction, Message(), Token);
        await transaction.CommitAsync(Token);
        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));

        Task RefusedAsync(Func<DbTransaction, Task> call) =>
            Assert.ThrowsAsync<InvalidOperationException>(() => call(transaction));
    }
}
