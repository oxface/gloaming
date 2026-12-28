namespace Gloaming.Messaging.StorageBehaviour;

// A claim beside a trigger of the consumer's that clears the lease after the claim wrote it, on a
// database whose claim returns the row it wrote. SQL Server reads the row back by its token and
// returns none: OutboxClaimTriggerTests proves that.
public abstract class UndoneLeaseBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // The statements that create the trigger on the harness's outbox table, for an update that meets
    // the condition on NEW.
    protected abstract string UndoLeaseSql(string outboxTable, string condition);

    // The message is free again at once. A batch offers it once, and the next dispatch of either
    // method offers it again.
    [Fact]
    public async Task Batch_WhoseMessageComesBackDuringItsClaim_OffersItOnce()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        await CreateTriggerAsync(harness, "NEW.lease_token IS NOT NULL");
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();

        var result = await dispatcher.DispatchBatchAsync(connection, 10, Token);

        Assert.Single(publisher.Messages);
        Assert.Equal(new OutboxBatchResult(0, 0, 1), result);
        // Two selections committed: the one that was offered and the one that ended the claim.
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 2 AND lease_token IS NULL AND dispatched_at IS NULL AND failure_count = 0"
            )
        );

        Assert.Equal(
            new OutboxBatchResult(0, 0, 1),
            await dispatcher.DispatchBatchAsync(connection, 10, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.ClaimLost,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(3, publisher.Messages.Count);
    }

    // The row that comes back keeps the lease of its second selection, which has the batch's token,
    // so the outcome is recorded.
    [Fact]
    public async Task Batch_WhoseMessageLosesOnlyItsFirstLease_OffersItOnceAndCompletesIt()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        await CreateTriggerAsync(harness, "NEW.lease_token IS NOT NULL AND NEW.attempts = 1");
        var publisher = new RecordingPublisher();

        var result = await harness
            .Dispatcher(publisher)
            .DispatchBatchAsync(await harness.DispatchConnectionAsync(), 10, Token);

        Assert.Single(publisher.Messages);
        Assert.Equal(new OutboxBatchResult(1, 0, 0), result);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 2 AND dispatched_at IS NOT NULL AND lease_token IS NULL"
            )
        );
    }

    private async Task CreateTriggerAsync(StorageHarness<TStore> harness, string condition)
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = UndoLeaseSql(harness.OutboxTable, condition);
        await command.ExecuteNonQueryAsync(Token);
    }
}
