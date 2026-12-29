namespace Gloaming.Messaging.StorageBehaviour;

// Which deliveries the inbox's lock step takes when it is asked for several. What two open
// transactions take beside each other is in InboxCompetitionBehaviour.
public abstract class InboxLockBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // The queue holds, beside the four eligible deliveries, one of each kind that is not. Nothing
    // of them is taken, also when the step may take more than there are.
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    [InlineData(100, 4)]
    public async Task LockStep_OverMixedDeliveries_TakesTheFirstEligibleInQueueOrder(
        int batchSize,
        int taken
    )
    {
        await using var harness = await HarnessAsync();
        var processed = Incoming();
        await ReceiveCommittedAsync(harness, processed);
        Assert.Equal(
            InboxProcessingResult.Processed,
            await StepAsync(harness, harness.Processor(), new RecordingHandler<TStore>())
        );
        await DeadLetterAsync(harness, "billing.refused", Incoming());
        await ReceiveCommittedAsync(harness, Incoming(), "shipping");
        var now = await harness.DatabaseNowAsync();
        await ReceiveAtAsync(harness, now.AddHours(1));
        // Stored in another order than they became available.
        var third = await ReceiveAtAsync(harness, now.AddMinutes(-2));
        var first = await ReceiveAtAsync(harness, now.AddMinutes(-4));
        var fourth = await ReceiveAtAsync(harness, now.AddMinutes(-1));
        var second = await ReceiveAtAsync(harness, now.AddMinutes(-3));

        await using var transaction = await harness.BeginAsync();
        var locked = await InboxLockStep.LockAsync(
            harness.Processor(),
            transaction.Transaction,
            Subscription,
            batchSize,
            Token
        );

        Guid[] queue = [first, second, third, fourth];
        Assert.Equal(queue.Take(taken), locked);
    }

    private static async Task<Guid> ReceiveAtAsync(
        StorageHarness<TStore> harness,
        DateTimeOffset availableAt
    )
    {
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        await harness.SetAsync(
            harness.InboxTable,
            message.MessageId,
            "available_at = @at",
            availableAt
        );
        return message.MessageId;
    }
}
