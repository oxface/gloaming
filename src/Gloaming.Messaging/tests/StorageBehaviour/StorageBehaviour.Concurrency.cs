namespace Gloaming.Messaging.StorageBehaviour;

// Dispatchers on their own connections share one table. No transaction is held while a message is
// published, so this holds on a single-writer database too.
public abstract partial class StorageBehaviour<TStore>
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationOutcome_AfterLeaseExpiryWithNoReclaim_IsStillRecorded(
        bool lateFailure
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var late = new BlockedPublisher(lateFailure);
        var dispatch = harness
            .Dispatcher(late, new OutboxPolicy<TStore>("billing.publish-failed"))
            .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token);
        try
        {
            await late.Entered.WaitAsync(TimeSpan.FromSeconds(10), Token);
            // Expiry permits a successor, but none claims: the token still fences the outcome to
            // this claim, so the late outcome is recorded.
            await harness.ExpireOutboxLeaseAsync(message.MessageId);
            late.Release();
            Assert.Equal(
                lateFailure ? OutboxDispatchResult.FailureRecorded : OutboxDispatchResult.Published,
                await dispatch.WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
        }
        finally
        {
            late.Release();
        }

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                lateFailure
                    ? "dead_lettered_at IS NOT NULL AND dispatched_at IS NULL AND lease_token IS NULL AND attempts = 1 AND failure_count = 1"
                    : "dispatched_at IS NOT NULL AND dead_lettered_at IS NULL AND lease_token IS NULL AND attempts = 1 AND failure_count = 0"
            )
        );
        var publisher = new RecordingPublisher();
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await harness
                .Dispatcher(publisher)
                .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token)
        );
        Assert.Empty(publisher.Messages);
    }

    [Fact]
    public async Task Dispatchers_ConcurrentOnOneBacklog_PublishEachMessageOnce()
    {
        await using var harness = await HarnessAsync();

        await DispatchConcurrentlyAsync(harness);
    }
}
