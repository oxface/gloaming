namespace Gloaming.Messaging.StorageBehaviour;

// What dispatchers do to each other and beside another open transaction on the outbox: they skip a
// row, wait for it or are fenced. Only a database with concurrent writers can run these, so SQL
// Server's and PostgreSQL's suites derive this class; what a second writer meets on SQLite is in
// SingleWriterTests. A suite can run this class alone in a mode that changes nothing for one
// session at a time.
public abstract class OutboxCompetitionBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<ServerStorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task UncommittedMessage_OnDispatch_IsSkippedWithoutWaitingAndPublishedAfterCommit()
    {
        await using var harness = await HarnessAsync();
        var committed = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, committed, Token);
            await transaction.CommitAsync();
        }

        await using var producer = await harness.BeginAsync();
        var pending = Message();
        await harness.Outbox.EnqueueAsync(producer.Transaction, pending, Token);

        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bound.CancelAfter(TimeSpan.FromSeconds(10));
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, bound.Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, bound.Token)
        );

        await producer.CommitAsync();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, bound.Token)
        );
        Assert.Equal(
            [committed.MessageId, pending.MessageId],
            publisher.Messages.Select(message => message.MessageId)
        );
    }

    [Fact]
    public async Task Dispatchers_ConcurrentOnOneBacklog_ShareItAndPublishEachMessageOnce()
    {
        await using var harness = await HarnessAsync();

        await DispatchConcurrentlyAsync(harness);
    }

    // Completion and failure accounting are fenced by the lease token alone. A finishing statement
    // that waits on another transaction's lock must evaluate the token on the row that transaction
    // commits, not on the version current when it started: a successor's claim fences the outcome,
    // an expired lease does not. The other transaction ends the lease itself, so nothing waits for
    // the clock.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PublicationOutcome_WaitingOnAnotherTransaction_IsFencedOnlyByASuccessorsClaim(
        bool publicationFails,
        bool successorClaims
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var successor = Guid.NewGuid();
        await using var held = await harness.BeginAsync();
        var now = await harness.DatabaseNowAsync();
        var publisher = new RecordingPublisher
        {
            Failing = publicationFails,
            OnPublish = (_, _) =>
                harness.SetAsync(
                    harness.OutboxTable,
                    message.MessageId,
                    successorClaims
                        ? $"lease_token = '{successor:D}', lease_until = @at, attempts = attempts + 1, revision = revision + 1"
                        : "lease_until = @at",
                    now.AddMinutes(successorClaims ? 1 : -1),
                    held.Transaction
                ),
        };

        var attempt = harness
            .Dispatcher(publisher, new OutboxPolicy<TStore>("billing.refused"))
            .DispatchNextAsync(await harness.DispatchConnectionAsync(), Token);
        await harness.WaitForBlockedSessionAsync();
        Assert.False(attempt.IsCompleted);
        await held.CommitAsync();

        Assert.Equal(
            successorClaims ? OutboxDispatchResult.ClaimLost
                : publicationFails ? OutboxDispatchResult.FailureRecorded
                : OutboxDispatchResult.Published,
            await attempt.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                successorClaims
                        ? $"attempts = 2 AND failure_count = 0 AND dispatched_at IS NULL AND dead_lettered_at IS NULL AND lease_token = '{successor:D}'"
                    : publicationFails
                        ? "attempts = 1 AND failure_count = 1 AND dead_lettered_at IS NOT NULL AND lease_token IS NULL"
                    : "attempts = 1 AND failure_count = 0 AND dispatched_at IS NOT NULL AND lease_token IS NULL"
            )
        );
    }
}
