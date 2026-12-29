namespace Gloaming.Messaging.StorageBehaviour;

// What the outbox dispatcher retains when publication, completion or accounting does not succeed.
public abstract class OutboxFailureBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicationOutcome_AfterCancellation_IsStillRecorded(bool fails)
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var publisher = new RecordingPublisher
        {
            Failing = fails,
            OnPublish = (_, _) => cancellation.CancelAsync(),
        };

        Assert.Equal(
            fails ? new OutboxDispatchResult(0, 1, 0) : new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(publisher)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, cancellation.Token)
        );

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                fails
                    ? "lease_token IS NULL AND failure_count = 1 AND dispatched_at IS NULL"
                    : "lease_token IS NULL AND failure_count = 0 AND dispatched_at IS NOT NULL"
            )
        );
    }

    [Fact]
    public async Task Publication_WhoseCompletionTheDatabaseRefuses_IsRepeatedWithTheSameIdAndPayload()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        await harness.RefuseWritesUnlessAsync(harness.OutboxTable, "dispatched_at IS NULL");
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);

        var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(async () =>
            await dispatcher.DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );

        Assert.Empty(unconfirmed.AccountingFailures);
        var failure = Assert.Single(unconfirmed.CompletionFailures);
        Assert.Equal(message.MessageId, failure.MessageId);
        AssertRefusedWrite(harness, failure.InnerException);
        await harness.AllowWritesAsync(harness.OutboxTable);
        await harness.ExpireOutboxLeaseAsync(message.MessageId);
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.Equal(2, publisher.Messages.Count);
        Assert.All(publisher.Messages, accepted =>
        {
            Assert.Equal(message.MessageId, accepted.MessageId);
            Assert.Equal(message.Payload.GetRawText(), accepted.Payload.GetRawText());
        });
    }

    [Fact]
    public async Task OutboxFailure_RefusedByTheDatabase_KeepsBothErrorsAndTheCommittedClaim()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publication = new IOException("network failed");
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, _) =>
            {
                await harness.RefuseWritesUnlessAsync(
                    harness.OutboxTable,
                    "lease_token IS NOT NULL"
                );
                throw publication;
            },
        };

        var failure = await UnconfirmedAsync(harness, message, publisher, failurePolicy: null);

        Assert.Same(publication, failure.InnerException);
        Assert.Same(publication, failure.PublicationFailure);
        AssertRefusedWrite(harness, failure.AccountingFailure);
    }

    // The claim returns both counts, and only a redrive makes them differ.
    [Fact]
    public async Task OutboxPolicy_FailureAfterARedrive_SeesTheLifetimeCountAndTheCountSinceTheRedrive()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        List<(long Lifetime, long SinceRedrive)> seen = [];
        var policy = new OutboxPolicy<TStore>(failure =>
        {
            seen.Add((failure.FailureCount, failure.FailuresSinceRedrive));
            return new FailureDecision.DeadLetter("billing.stopped");
        });
        var dispatcher = harness.Dispatcher(new RecordingPublisher { Failing = true }, policy);
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        await using (var transaction = await harness.BeginAsync())
        {
            var letter = await harness.OutboxDeadLetters.GetAsync(
                transaction.Transaction,
                Route,
                message.MessageId,
                Token
            );
            Assert.NotNull(letter);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await harness.OutboxDeadLetters.RedriveAsync(
                    transaction.Transaction,
                    Route,
                    letter.MessageId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );

        Assert.Equal([(1L, 1L), (2L, 1L)], seen);
    }

    // A policy that throws, or decides nothing the store can record, leaves the failure uncharged
    // under the committed claim and keeps both errors.
    [Theory]
    [InlineData("throw")]
    [InlineData("null")]
    [InlineData("delay")]
    [InlineData("code")]
    public async Task OutboxFailure_PolicyGivesNoRecordableDecision_KeepsBothErrorsAndTheCommittedClaim(
        string fault
    )
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publication = new IOException("network failed");
        var publisher = new RecordingPublisher { OnPublish = (_, _) => throw publication };
        var classification = new InvalidOperationException("classification failed");
        var policy = new OutboxPolicy<TStore>(_ =>
            fault switch
            {
                "throw" => throw classification,
                "null" => null!,
                "delay" => new FailureDecision.RetryAfter(TimeSpan.FromTicks(-1), "invalid"),
                _ => new FailureDecision.DeadLetter(new string('c', 129)),
            }
        );

        var failure = await UnconfirmedAsync(harness, message, publisher, policy);

        Assert.Same(publication, failure.PublicationFailure);
        if (fault == "throw")
            Assert.Same(classification, failure.AccountingFailure);
        else
            Assert.IsType<InvalidOperationException>(failure.AccountingFailure);
    }

    [Fact]
    public async Task OutboxRetryDelay_FailedMessage_DefersItUntilTheDelayEnds()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publisher = new RecordingPublisher { Failing = true };
        var dispatcher = harness.Dispatcher(
            publisher,
            options: new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.FromHours(1),
            }
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        var backlog = await ReadAsync(harness, tx => harness.BacklogAsync(tx, Route));
        Assert.Equal((1L, 0L, 1L), (backlog.Pending, backlog.Eligible, backlog.Delayed));
        Assert.Null(backlog.OldestEligibleAge);

        publisher.Failing = false;
        await harness.SetAsync(
            harness.OutboxTable,
            message.MessageId,
            "available_at = @at",
            await harness.DatabaseNowAsync()
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
    }

    [Fact]
    public async Task OutboxRetryDelay_OfZero_LeavesTheMessageClaimableAtOnce()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await EnqueueCommittedAsync(harness, message);
        var publisher = new RecordingPublisher { Failing = true };
        var dispatcher = harness.Dispatcher(
            publisher,
            new OutboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(
                TimeSpan.Zero,
                "billing.transient"
            ))
        );
        var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "failure_count = 1 AND last_failure_code = 'billing.transient' AND dead_lettered_at IS NULL AND lease_token IS NULL"
            )
        );

        publisher.Failing = false;

        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);
    }

    // The smallest step above zero, both as the configured delay and as a policy's decision.
    [Fact]
    public async Task OutboxRetryDelay_OfOneMicrosecond_IsAdmittedAndRecorded()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        var delay = TimeSpan.FromMicroseconds(1);
        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new OutboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(
                delay,
                "billing.transient"
            )),
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = delay }
        );

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );

        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "failure_count = 1 AND last_failure_code = 'billing.transient' AND dead_lettered_at IS NULL AND lease_token IS NULL"
            )
        );
    }

    // A policy can park a message with a delay past the last time a column holds.
    [Fact]
    public async Task OutboxRetryDelay_OfTheLongestTimeSpan_IsRecordedAndDefersTheMessage()
    {
        await using var harness = await HarnessAsync();
        await EnqueueCommittedAsync(harness, Message());
        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new OutboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(
                TimeSpan.MaxValue,
                "billing.parked"
            ))
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 1, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchAsync(connection, 1, Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "failure_count = 1 AND last_failure_code = 'billing.parked' AND dead_lettered_at IS NULL AND lease_token IS NULL"
            )
        );
    }

    // Dispatches the one queued message, whose failure cannot be recorded, and checks that the
    // error names it and that its committed claim stays as it was.
    private static async Task<OutboxFailureAccountingException> UnconfirmedAsync(
        StorageHarness<TStore> harness,
        OutgoingMessage message,
        RecordingPublisher publisher,
        OutboxPolicy<TStore>? failurePolicy
    )
    {
        var unconfirmed = await Assert.ThrowsAsync<OutboxOutcomeNotConfirmedException>(async () =>
            await harness
                .Dispatcher(publisher, failurePolicy)
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );
        Assert.Empty(unconfirmed.CompletionFailures);
        var failure = Assert.Single(unconfirmed.AccountingFailures);
        Assert.Equal(message.MessageId, failure.MessageId);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "lease_token IS NOT NULL AND attempts = 1 AND revision = 1 AND failure_count = 0 AND last_failure_code IS NULL AND dead_lettered_at IS NULL"
            )
        );
        return failure;
    }
}
