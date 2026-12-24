using System.Data.Common;
using System.Text.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// What an inbox processing step retains when its handler fails, is cancelled or ends the
// transaction, and what either store does with a retained row that no longer forms an envelope.
public abstract partial class StorageBehaviour<TStore>
{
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
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, harness.Processor(), handler, cancellation.Token)
        );

        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "failure_count = 1 AND revision = 1 AND processed_at IS NULL"
            )
        );
    }

    [Fact]
    public async Task ProcessingStep_CancelledInHandler_StaysUnchargedAndRollsBackWithTheCallerTransaction()
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (_, token) =>
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            },
        };
        await using (var transaction = await harness.BeginAsync())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                harness
                    .Processor()
                    .ProcessNextAsync(
                        transaction.Transaction,
                        Subscription,
                        handler,
                        cancellation.Token
                    )
            );
            await transaction.RollbackAsync();
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));
        handler.AfterWrite = null;
        Assert.Equal(
            InboxProcessingResult.Processed,
            await StepAsync(harness, harness.Processor(), handler)
        );
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
    }

    // The savepoint ends with the handler's transaction, so the failure cannot be charged; what the
    // handler committed itself stays committed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessingStep_HandlerEndsTheTransaction_LeavesDeliveryPendingAndUncharged(
        bool commits
    )
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = (delivery, token) =>
                commits
                    ? delivery.Transaction.CommitAsync(token)
                    : delivery.Transaction.RollbackAsync(token),
        };
        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
            );
            Assert.Equal(message.MessageId, failure.MessageId);
            Assert.IsType<InvalidOperationException>(failure.ProcessingFailure);
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(commits ? 1L : 0L, await CountAsync(harness, harness.InvoiceTable));
    }

    // Npgsql and Microsoft.Data.Sqlite can leave the old transaction object looking live once
    // another transaction begins on its connection; the step's savepoint is gone all the same.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task ProcessingStep_HandlerBeginsAnotherTransaction_LeavesDeliveryPendingAndUncharged(
        bool commits,
        bool asSql
    )
    {
        await using var harness = await HarnessAsync();
        var message = Incoming();
        await ReceiveCommittedAsync(harness, message);
        var handler = new InvoiceHandler<TStore>(harness)
        {
            AfterWrite = async (delivery, token) =>
            {
                if (asSql)
                {
                    await using var command = delivery.Transaction.Connection!.CreateCommand();
                    command.Transaction = delivery.Transaction;
                    command.CommandText = (commits ? "COMMIT" : "ROLLBACK") + "; BEGIN TRANSACTION";
                    await command.ExecuteNonQueryAsync(token);
                    return;
                }

                var connection = delivery.Transaction.Connection!;
                if (commits)
                    await delivery.Transaction.CommitAsync(token);
                else
                    await delivery.Transaction.RollbackAsync(token);
                await connection.BeginTransactionAsync(token);
            },
        };
        await using (var transaction = await harness.BeginAsync())
        {
            var failure = await Assert.ThrowsAsync<InboxFailureAccountingException>(() =>
                harness
                    .Processor()
                    .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
            );
            Assert.Equal(message.MessageId, failure.MessageId);
        }

        await AssertPendingAndUnchargedAsync(harness);
        Assert.Equal(commits ? 1L : 0L, await CountAsync(harness, harness.InvoiceTable));
    }

    // Without a delay the next step takes the delivery again; with one it is skipped until then.
    [Theory]
    [InlineData(0, InboxProcessingResult.FailureRecorded)]
    [InlineData(3600, InboxProcessingResult.NoWork)]
    public async Task InboxRetryDelay_ZeroOrAnHour_DefersTheNextAttemptOnlyWhenPositive(
        int seconds,
        InboxProcessingResult next
    )
    {
        await using var harness = await HarnessAsync();
        await ReceiveCommittedAsync(harness, Incoming());
        var processor = harness.Processor(retryDelay: TimeSpan.FromSeconds(seconds));
        var handler = new InvoiceHandler<TStore>(harness) { Failing = true };

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, processor, handler)
        );
        Assert.Equal(next, await StepAsync(harness, processor, handler));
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

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, processor, handler)
        );
        Assert.Equal(InboxProcessingResult.NoWork, await StepAsync(harness, processor, handler));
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
                    .ProcessNextAsync(transaction.Transaction, Subscription, handler, Token)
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

    // Only another writer can retain what current admission rejects.
    private static readonly Dictionary<string, string> Defects = new()
    {
        ["name"] = "message_name = ''",
        ["depth"] = $"payload = '{new string('[', 70)}{new string(']', 70)}'",
    };

    private const string Envelope =
        "message_name, schema_version, payload, tenant_key, correlation_id, causation_id, trace_parent, trace_state";

    // The row is dead-lettered under the fixed technical code, without the publisher or the policy
    // seeing it and without holding up the message behind it. An operator's retry without a repair
    // ends the same way.
    [Theory]
    [InlineData("name")]
    [InlineData("depth")]
    public async Task OutboxDispatch_UnreadableMessage_DeadLettersItWithoutBlockingLaterWork(
        string defect
    )
    {
        await using var harness = await HarnessAsync();
        var unreadable = Message();
        var later = Message();
        await EnqueueCommittedAsync(harness, unreadable, later);
        await harness.SetAsync(
            harness.OutboxTable,
            unreadable.MessageId,
            Defects[defect] + ", available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );
        object[] retained = await RowAsync(
            harness,
            harness.OutboxTable,
            unreadable.MessageId,
            Envelope
        );
        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(
            publisher,
            new OutboxPolicy<TStore>(_ => throw new InvalidOperationException("must not run"))
        );
        var connection = await harness.DispatchConnectionAsync();

        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Empty(publisher.Messages);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NOT NULL AND lease_token IS NULL AND attempts = 1 AND revision = 2 AND failure_count = 1 AND failures_since_redrive = 1"
            )
        );
        Assert.Equal(
            retained,
            await RowAsync(harness, harness.OutboxTable, unreadable.MessageId, Envelope)
        );
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(later.MessageId, Assert.Single(publisher.Messages).MessageId);

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.OutboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Route,
                        new(FailureCode: MessagingFailureCodes.MaterializationFailed),
                        Token
                    )
                ).Items
            );
            Assert.Equal(unreadable.MessageId, letter.MessageId);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await harness.OutboxDeadLetters.RetryAsync(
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
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dead_lettered_at IS NOT NULL AND attempts = 2 AND revision = 5 AND failure_count = 2 AND failures_since_redrive = 1 AND redrive_count = 1"
            )
        );
        Assert.Single(publisher.Messages);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("depth")]
    public async Task ProcessingStep_UnreadableDelivery_DeadLettersItWithoutBlockingLaterWork(
        string defect
    )
    {
        await using var harness = await HarnessAsync();
        var unreadable = Incoming();
        var later = Incoming();
        await ReceiveCommittedAsync(harness, unreadable);
        await ReceiveCommittedAsync(harness, later);
        await harness.SetAsync(
            harness.InboxTable,
            unreadable.MessageId,
            Defects[defect] + ", available_at = @at",
            (await harness.DatabaseNowAsync()).AddMinutes(-1)
        );
        object[] retained = await RowAsync(
            harness,
            harness.InboxTable,
            unreadable.MessageId,
            Envelope
        );
        var handler = new RecordingHandler<TStore>();
        var processor = harness.Processor(
            new InboxPolicy<TStore>(_ => throw new InvalidOperationException("must not run"))
        );

        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, processor, handler)
        );
        Assert.Empty(handler.Handled);
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NOT NULL AND revision = 1 AND failure_count = 1 AND failures_since_redrive = 1"
            )
        );
        Assert.Equal(
            retained,
            await RowAsync(harness, harness.InboxTable, unreadable.MessageId, Envelope)
        );
        Assert.Equal(InboxProcessingResult.Processed, await StepAsync(harness, processor, handler));
        Assert.Equal(later.MessageId, Assert.Single(handler.Handled).MessageId);

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.InboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Subscription,
                        Producer,
                        new(FailureCode: MessagingFailureCodes.MaterializationFailed),
                        Token
                    )
                ).Items
            );
            Assert.Equal(unreadable.MessageId, letter.MessageId);
            Assert.Equal(
                DeadLetterRedriveResult.Redriven,
                await harness.InboxDeadLetters.RetryAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    letter.MessageId,
                    letter.ReceiptId,
                    letter.Revision,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        // Without a policy the default would retry a handler's failure; this one still stops.
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await StepAsync(harness, harness.Processor(), handler)
        );
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "dead_lettered_at IS NOT NULL AND revision = 3 AND failure_count = 2 AND failures_since_redrive = 1 AND redrive_count = 1"
            )
        );
        Assert.Single(handler.Handled);
    }

    // The one retained delivery is as intake left it.
    private static async Task AssertPendingAndUnchargedAsync(StorageHarness<TStore> harness) =>
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0 AND revision = 0"
            )
        );

    // The given columns of one row, as the driver reads them. Only the suite's fixed names are
    // concatenated.
    private static async Task<object[]> RowAsync(
        StorageHarness<TStore> harness,
        string table,
        Guid messageId,
        string columns
    )
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = $"SELECT message_id, {columns} FROM {table}";
        await using var reader = await command.ExecuteReaderAsync(Token);
        while (await reader.ReadAsync(Token))
        {
            if (reader.GetGuid(0) != messageId)
                continue;
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            return values[1..];
        }

        throw new InvalidOperationException($"No row of {table} has the message ID {messageId}.");
    }
}
