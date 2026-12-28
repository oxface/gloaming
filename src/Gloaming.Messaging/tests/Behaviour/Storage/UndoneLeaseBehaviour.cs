namespace Gloaming.Messaging.StorageBehaviour;

// A claim beside a trigger of the consumer's that clears the lease after the claim wrote it, on a
// database that claims a batch in one statement and returns the rows as it wrote them. The
// statement takes a row once, so the batch offers it once; its outcome is recorded if the row
// carries the batch's token when the outcome is written, and is a lost claim if not. SQL Server
// reads the row back by its token and returns none: OutboxClaimTriggerTests proves that.
// OutboxBatchTests has a claim that repeats a statement and meets such a row again.
public abstract class UndoneLeaseBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // The statements that create the trigger on the harness's outbox table, for an update that meets
    // the condition on NEW.
    protected abstract string UndoLeaseSql(string outboxTable, string condition);

    // The message is free again at once. A batch offers it once and counts the claim as lost, and
    // the next dispatch of either method offers it again.
    [Fact]
    public async Task Batch_WhoseMessageLosesEveryLease_OffersItOnceAndLosesTheClaim()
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
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 1 AND lease_token IS NULL AND dispatched_at IS NULL AND failure_count = 0"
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

    // Two messages in one batch: only the one that keeps the batch's token completes. The next
    // batch claims the other one again, keeps that lease and completes it.
    [Fact]
    public async Task Batch_WhereOneMessageLosesItsFirstLease_CompletesTheOtherAndThenThatOne()
    {
        await using var harness = await HarnessAsync();
        var losing = new OutgoingMessage(Guid.NewGuid(), Route, Route, 2, Amount(), "tenant-alpha");
        await EnqueueCommittedAsync(harness, losing, Message());
        await CreateTriggerAsync(
            harness,
            "NEW.lease_token IS NOT NULL AND NEW.attempts = 1 AND NEW.schema_version = 2"
        );
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxBatchResult(1, 0, 1),
            await dispatcher.DispatchBatchAsync(connection, 10, Token)
        );
        Assert.Equal(2, publisher.Messages.Count);
        Assert.Equal(
            new OutboxBatchResult(1, 0, 0),
            await dispatcher.DispatchBatchAsync(connection, 10, Token)
        );

        Assert.Equal(losing.MessageId, publisher.Messages.Last().MessageId);
        Assert.Equal(3, publisher.Messages.Count);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 2 AND schema_version = 2 AND dispatched_at IS NOT NULL"
            )
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "attempts = 1 AND schema_version = 1 AND dispatched_at IS NOT NULL"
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
