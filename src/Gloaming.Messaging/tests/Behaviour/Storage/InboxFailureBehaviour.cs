using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// What an inbox processing step retains when its handler fails or the caller cancels.
public abstract class InboxFailureBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Savepoint rollback and accounting ignore the caller's token: the failure already happened,
    // and cancelling its record would only lose it.
    [Fact]
    public async Task InboxFailure_AfterCancellation_IsStillRecorded()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (_, _) => cancellation.CancelAsync(),
            Failing = true,
        };

        Assert.Equal(
            new InboxProcessingResult(0, 1),
            await StepAsync(harness, harness.Processor(), handler, cancellation.Token)
        );

        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 1 AND revision = 1 AND processed_at IS NULL AND dead_lettered_at IS NULL"
            )
        );
    }

    // A plain handler that writes, sees its token cancelled and still returns normally has an
    // outcome: the step completes the delivery with the write. Only EfInboxHandler refuses to
    // save after cancellation, so only its step rolls back.
    [Fact]
    public async Task ProcessingStep_WhenAPlainHandlerReturnsAfterCancellation_CompletesWithItsWrite()
    {
        await using var harness = await HarnessAsync();
        var incoming = Incoming();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Inbox.ReceiveAsync(
                transaction.Transaction,
                Subscription,
                incoming,
                Token
            );
            await transaction.CommitAsync();
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        bool observedCancellation = false;
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (_, token) =>
            {
                await cancellation.CancelAsync();
                observedCancellation = token.IsCancellationRequested;
            },
        };
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                new InboxProcessingResult(1, 0),
                await harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        batchSize: 1,
                        cancellation.Token
                    )
            );
            await transaction.CommitAsync();
        }

        Assert.True(observedCancellation);
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
    }

    // A store has one inbox failure policy; it tells subscriptions apart by the key it receives.
    [Fact]
    public async Task InboxFailurePolicy_SharedByTwoSubscriptions_ClassifiesEachByItsSubscriptionKey()
    {
        await using var harness = await HarnessAsync();
        string[] subscriptions = [Subscription, "billing.audit"];
        await using (var transaction = await harness.BeginAsync())
        {
            foreach (string subscription in subscriptions)
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    subscription,
                    Incoming(),
                    Token
                );
            await transaction.CommitAsync();
        }

        var processor = harness.Processor(
            new InboxPolicy<TStore>(failure => new FailureDecision.DeadLetter(
                $"{failure.SubscriptionKey}.failed"
            ))
        );
        var handler = new InvoiceHandler<TStore>(harness) { Failing = true };
        foreach (string subscription in subscriptions)
        {
            await using var transaction = await harness.BeginAsync();
            Assert.Equal(
                new InboxProcessingResult(0, 1),
                await processor.ProcessAsync(
                    transaction.Transaction,
                    subscription,
                    handler,
                    batchSize: 1,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        await using (var transaction = await harness.BeginAsync())
        {
            foreach (string subscription in subscriptions)
            {
                var letter = Assert.Single(
                    (
                        await harness.InboxDeadLetters.ListAsync(
                            transaction.Transaction,
                            subscription,
                            Producer,
                            new(),
                            Token
                        )
                    ).Items
                );
                Assert.Equal($"{subscription}.failed", letter.LastFailureCode);
            }

            await transaction.RollbackAsync();
        }
    }

    // Without a delay the next step takes the delivery again; with one it is skipped until then.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(3600, 0)]
    public async Task InboxRetryDelay_ZeroOrAnHour_DefersTheNextAttemptOnlyWhenPositive(
        int seconds,
        int failures
    )
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        var processor = harness.Processor(retryDelay: TimeSpan.FromSeconds(seconds));
        var handler = new InvoiceHandler<TStore>(harness) { Failing = true };

        Assert.Equal(new InboxProcessingResult(0, 1), await StepAsync(harness, processor, handler));
        Assert.Equal(
            new InboxProcessingResult(0, failures),
            await StepAsync(harness, processor, handler)
        );
    }

    // A policy's own zero delay, like the configured one.
    [Fact]
    public async Task InboxRetryDelay_OfZeroDecidedByThePolicy_IsRecordedAndElapsedAtOnce()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        var processor = harness.Processor(
            new InboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(
                TimeSpan.Zero,
                "billing.transient"
            ))
        );
        var handler = new RecordingHandler<TStore> { Failing = true };

        Assert.Equal(new InboxProcessingResult(0, 1), await StepAsync(harness, processor, handler));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 1 AND last_failure_code = 'billing.transient' AND dead_lettered_at IS NULL"
            )
        );
        Assert.Equal(new InboxProcessingResult(0, 1), await StepAsync(harness, processor, handler));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "failure_count = 2"));
    }

    // A policy can park a delivery with a delay past the last time a column holds.
    [Fact]
    public async Task InboxRetryDelay_OfTheLongestTimeSpan_IsRecordedAndDefersTheDelivery()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        var processor = harness.Processor(
            new InboxPolicy<TStore>(_ => new FailureDecision.RetryAfter(
                TimeSpan.MaxValue,
                "billing.parked"
            ))
        );
        var handler = new RecordingHandler<TStore> { Failing = true };

        Assert.Equal(new InboxProcessingResult(0, 1), await StepAsync(harness, processor, handler));
        Assert.Equal(new InboxProcessingResult(0, 0), await StepAsync(harness, processor, handler));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 1 AND last_failure_code = 'billing.parked' AND dead_lettered_at IS NULL"
            )
        );
    }

    // A policy that throws, decides nothing the store can record or ends the transaction, and a
    // database that refuses the record all fail the step with both errors and leave no trace.
    [Theory]
    [InlineData("throw")]
    [InlineData("null")]
    [InlineData("delay")]
    [InlineData("code")]
    [InlineData("database")]
    [InlineData("commit")]
    [InlineData("rollback")]
    public async Task InboxFailure_CannotBeRecorded_KeepsBothErrorsAndChargesNothing(string fault)
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        if (fault == "database")
            await harness.RefuseWritesUnlessAsync(harness.InboxTable, "failure_count = 0");
        var processing = new IOException("handler failed");
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (_, _) => throw processing,
        };
        var classification = new InvalidOperationException("classification failed");
        DbTransaction? step = null;
        var policy = new InboxPolicy<TStore>(_ =>
        {
            if (fault == "commit")
                step!.Commit();
            else if (fault == "rollback")
                step!.Rollback();

            return fault switch
            {
                "throw" => throw classification,
                "null" => null!,
                "delay" => new FailureDecision.RetryAfter(TimeSpan.FromTicks(-1), "invalid"),
                "code" => new FailureDecision.DeadLetter(new string('c', 129)),
                _ => new FailureDecision.DeadLetter("review"),
            };
        });

        await using (var transaction = await harness.BeginAsync())
        {
            step = transaction.Transaction;
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor(policy)
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        batchSize: 1,
                        Token
                    )
            );
            Assert.Equal(Subscription, failure.SubscriptionKey);
            Assert.Equal(Producer, failure.ProducerKey);
            Assert.Equal(message.MessageId, failure.MessageId);
            Assert.Same(processing, failure.ProcessingFailure);
            Assert.Same(processing, failure.InnerException);
            if (fault == "database")
                AssertRefusedWrite(harness, failure.AccountingFailure);
            else if (fault == "throw")
                Assert.Same(classification, failure.AccountingFailure);
            else
                Assert.IsType<InvalidOperationException>(failure.AccountingFailure);
            if (fault is not ("commit" or "rollback"))
                await transaction.RollbackAsync();
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
    }
}
