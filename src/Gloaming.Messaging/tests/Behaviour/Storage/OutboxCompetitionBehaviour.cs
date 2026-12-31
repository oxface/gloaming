using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// What a dispatcher does beside another open transaction on the outbox: it skips a row, waits for
// it or is fenced; and what an operator's discard or redrive does beside another one of the same dead
// letter. Only a database with concurrent writers can run these, so SQL Server's and
// PostgreSQL's suites derive this class; what a second writer meets on SQLite is in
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
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, bound.Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, bound.Token)
        );

        await producer.CommitAsync();
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, bound.Token)
        );
        Assert.Equal(
            [committed.MessageId, pending.MessageId],
            publisher.Messages.Select(message => message.MessageId)
        );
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
            .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token);
        await harness.WaitForBlockedSessionAsync();
        Assert.False(attempt.IsCompleted);
        await held.CommitAsync();

        Assert.Equal(
            successorClaims ? new OutboxDispatchResult(0, 0, 1)
                : publicationFails ? new OutboxDispatchResult(0, 1, 0)
                : new OutboxDispatchResult(1, 0, 0),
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

    // Two operators who read the same dead letter. The second call waits for the first one's
    // transaction, and its condition no longer holds after the commit.
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OutboxDiscardOrRedrive_OfALetterThatAnOpenOneChanged_IsNotAppliedAfterItsCommit(
        bool firstDiscards,
        bool secondDiscards
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await DeadLetterAsync(harness, "billing.refused", message);
        var letter = Assert.IsType<OutboxDeadLetter>(
            await ReadAsync(harness, transaction =>
                harness.OutboxDeadLetters.GetAsync(transaction, Route, message.MessageId, Token)
            )
        );
        await using var first = await harness.BeginAsync();
        await using var second = await harness.BeginAsync();
        Assert.True(await AppliesAsync(first.Transaction, firstDiscards));

        var waiting = AppliesAsync(second.Transaction, secondDiscards);
        await harness.WaitForBlockedSessionAsync();
        Assert.False(waiting.IsCompleted);
        await first.CommitAsync();
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token));
        await second.CommitAsync();

        Assert.Equal(firstDiscards ? 0L : 1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(
            firstDiscards ? 0L : 1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NULL AND redrive_count = 1"
            )
        );

        async Task<bool> AppliesAsync(DbTransaction transaction, bool discards) =>
            discards
                ? await harness.OutboxDeadLetters.DiscardAsync(
                    transaction,
                    Route,
                    letter.MessageId,
                    letter.Revision,
                    Token
                ) == DeadLetterDiscardResult.Discarded
                : await harness.OutboxDeadLetters.RedriveAsync(
                    transaction,
                    Route,
                    letter.MessageId,
                    letter.Revision,
                    Token
                ) == DeadLetterRedriveResult.Redriven;
    }
}
