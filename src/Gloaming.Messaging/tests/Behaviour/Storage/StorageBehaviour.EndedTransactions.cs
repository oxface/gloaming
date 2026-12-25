using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// A transaction that ended before the storage operation it is handed to.
public abstract partial class StorageBehaviour<TStore>
{
    // Closing its connection ends the caller's transaction, and every driver then clears the
    // transaction's connection.
    [Fact]
    public async Task StorageOperations_AfterTheirConnectionClosed_AreRefusedByName()
    {
        await using var harness = await HarnessAsync();
        await using var ended = await harness.BeginAsync();
        await ended.Transaction.Connection!.CloseAsync();

        await AssertRefusedByNameAsync(harness, ended.Transaction);
    }

    // The operation itself refuses the transaction, and says which one it was, before any SQL.
    protected static async Task AssertRefusedByNameAsync(
        StorageHarness<TStore> harness,
        DbTransaction ended
    )
    {
        await RefusedAsync("Enqueue", harness.Outbox.EnqueueAsync(ended, Message(), Token));
        await RefusedAsync(
            "Inbox intake",
            harness.Inbox.ReceiveAsync(ended, Subscription, Incoming(), Token)
        );

        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));

        static async Task RefusedAsync(string operation, Task call) =>
            Assert.Contains(
                operation,
                (await Assert.ThrowsAsync<InvalidOperationException>(() => call)).Message
            );
    }
}
