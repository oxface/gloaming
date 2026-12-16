using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// The outbox and inbox behaviours every storage path keeps. A suite derives this class once and
// supplies the harness; xUnit runs the inherited facts under the derived class's name. The
// caller owns every connection and transaction, and nothing is registered.
public abstract class StorageBehaviour<TStore>
{
    protected const string Route = "billing.invoiced";
    protected const string Subscription = "billing";
    protected const string Producer = "orders";

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    [Fact]
    public async Task EnqueueJoinsTheCallersTransactionAndDispatchPublishesTheCommittedMessageOnce()
    {
        await using var harness = await HarnessAsync();

        var discarded = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await InvoiceAsync(harness, transaction.Transaction, discarded.MessageId);
            await harness.Outbox.EnqueueAsync(transaction.Transaction, discarded, Token);
            await transaction.RollbackAsync();
        }

        var committed = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await InvoiceAsync(harness, transaction.Transaction, committed.MessageId);
            await harness.Outbox.EnqueueAsync(transaction.Transaction, committed, Token);
            await transaction.CommitAsync();
        }

        Assert.Equal(1L, await CountAsync(harness, harness.OutboxTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));

        var publisher = new RecordingPublisher();
        var dispatcher = harness.Dispatcher(publisher);
        var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
        );

        var published = Assert.Single(publisher.Messages);
        Assert.Equal(committed.MessageId, published.MessageId);
        Assert.Equal(Route, published.RouteKey);
        Assert.Equal(7, published.Payload.GetProperty("amount").GetInt32());
        Assert.Equal(
            1L,
            await CountAsync(harness, harness.OutboxTable, "dispatched_at IS NOT NULL")
        );
    }

    [Fact]
    public async Task AFailedPublicationIsDeadLetteredRetriedObservedAndDeletedWhenCompleted()
    {
        await using var harness = await HarnessAsync();
        var message = Message();
        await using (var transaction = await harness.BeginAsync())
        {
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
            await transaction.CommitAsync();
        }

        var publisher = new RecordingPublisher { Failing = true };
        var dispatcher = harness.Dispatcher(publisher, new DeadLetterEveryOutboxFailure());
        var connection = await harness.DispatchConnectionAsync();
        Assert.Equal(
            OutboxDispatchResult.FailureRecorded,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(
            OutboxDispatchResult.NoWork,
            await dispatcher.DispatchNextAsync(connection, Token)
        );

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.OutboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Route,
                        new(),
                        Token
                    )
                ).Items
            );
            Assert.Equal(message.MessageId, letter.MessageId);
            Assert.Equal("billing.publish-failed", letter.LastFailureCode);
            Assert.Equal(
                OutboxRetryResult.Retried,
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

        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(1L, await harness.PendingAsync(transaction.Transaction, Route));
            await transaction.CommitAsync();
        }

        publisher.Failing = false;
        Assert.Equal(
            OutboxDispatchResult.Published,
            await dispatcher.DispatchNextAsync(connection, Token)
        );
        Assert.Equal(message.MessageId, Assert.Single(publisher.Messages).MessageId);

        DateTimeOffset cutoff = await harness.DatabaseNowAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                1,
                await harness.DeleteCompletedAsync(transaction.Transaction, Route, cutoff)
            );
            await transaction.CommitAsync();
        }
        Assert.Equal(0L, await CountAsync(harness, harness.OutboxTable));
    }

    [Fact]
    public async Task IntakeDeduplicatesAndProcessingCommitsTheHandlersWriteWithTheCompletion()
    {
        await using var harness = await HarnessAsync();
        var incoming = Incoming();

        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxReceiveResult.Queued,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    incoming,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxReceiveResult.AlreadyReceived,
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    incoming,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        var processor = harness.Processor();
        var handler = new InvoiceHandler(harness);
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.NoWork,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }

        Assert.Equal(incoming.MessageId, Assert.Single(handler.Handled));
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));
        Assert.Equal(1L, await CountAsync(harness, harness.InboxTable, "processed_at IS NOT NULL"));
    }

    [Fact]
    public async Task AFailedHandlerLeavesNoWriteAndIsDeadLetteredRetriedProcessedAndDeleted()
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

        var processor = harness.Processor(subscription =>
            subscription == Subscription ? new DeadLetterEveryInboxFailure() : null
        );
        var handler = new InvoiceHandler(harness) { Failing = true };
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        Assert.Equal(0L, await CountAsync(harness, harness.InvoiceTable));

        await using (var transaction = await harness.BeginAsync())
        {
            var letter = Assert.Single(
                (
                    await harness.InboxDeadLetters.ListAsync(
                        transaction.Transaction,
                        Subscription,
                        Producer,
                        new(),
                        Token
                    )
                ).Items
            );
            Assert.Equal("billing.handler-failed", letter.LastFailureCode);
            Assert.Equal(
                InboxRetryResult.Retried,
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

        handler.Failing = false;
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                InboxProcessingResult.Processed,
                await processor.ProcessNextAsync(
                    transaction.Transaction,
                    Subscription,
                    handler,
                    Token
                )
            );
            await transaction.CommitAsync();
        }
        Assert.Equal(1L, await CountAsync(harness, harness.InvoiceTable));

        DateTimeOffset cutoff = await harness.DatabaseNowAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            Assert.Equal(
                1,
                await harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    Subscription,
                    Producer,
                    cutoff
                )
            );
            await transaction.CommitAsync();
        }
        Assert.Equal(0L, await CountAsync(harness, harness.InboxTable));
    }

    private static async Task InvoiceAsync(
        StorageHarness<TStore> harness,
        DbTransaction transaction,
        Guid id
    )
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO " + harness.InvoiceTable + " (id) VALUES (@id)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "id";
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync(Token);
    }

    // Only the harness's quoted table names and this file's fixed predicates are concatenated.
    private static async Task<long> CountAsync(
        StorageHarness<TStore> harness,
        string table,
        string? where = null
    )
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM " + table + (where is null ? "" : " WHERE " + where);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(Token),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    private static JsonElement Amount() => JsonSerializer.SerializeToElement(new { amount = 7 });

    private static OutgoingMessage Message() =>
        new(Guid.NewGuid(), Route, Route, 1, Amount(), "tenant-alpha");

    private static IncomingMessage Incoming() =>
        new(Guid.NewGuid(), Producer, "orders.placed", 1, Amount(), "tenant-alpha");

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public ConcurrentQueue<OutgoingMessage> Messages { get; } = new();
        public bool Failing { get; set; }

        public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (Failing)
                throw new InvalidOperationException("The broker refused the message.");
            Messages.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    private sealed class InvoiceHandler(StorageHarness<TStore> harness) : IInboxHandler<TStore>
    {
        public List<Guid> Handled { get; } = [];
        public bool Failing { get; set; }

        public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
        {
            await InvoiceAsync(harness, delivery.Transaction, delivery.Message.MessageId);
            if (Failing)
                throw new InvalidOperationException("The invoice could not be issued.");
            Handled.Add(delivery.Message.MessageId);
        }
    }

    private sealed class DeadLetterEveryOutboxFailure : IOutboxFailurePolicy<TStore>
    {
        public OutboxFailureDecision Decide(OutboxFailure failure) =>
            new OutboxFailureDecision.DeadLetter("billing.publish-failed");
    }

    private sealed class DeadLetterEveryInboxFailure : IInboxFailurePolicy<TStore>
    {
        public InboxFailureDecision Decide(InboxFailure failure) =>
            new InboxFailureDecision.DeadLetter("billing.handler-failed");
    }
}
