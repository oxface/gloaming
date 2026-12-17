namespace Gloaming.Messaging.StorageBehaviour;

// Dead-letter pages: each store's paging SQL reads after the continuation's position.
public abstract partial class StorageBehaviour<TStore>
{
    [Fact]
    public async Task OutboxDeadLettersPageInDeadLetterOrderAfterTheContinuation()
    {
        await using var harness = await HarnessAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            for (int index = 0; index < 3; index++)
                await harness.Outbox.EnqueueAsync(transaction.Transaction, Message(), Token);
            await transaction.CommitAsync();
        }

        var dispatcher = harness.Dispatcher(
            new RecordingPublisher { Failing = true },
            new DeadLetterEveryOutboxFailure()
        );
        var connection = await harness.DispatchConnectionAsync();
        for (int index = 0; index < 3; index++)
            Assert.Equal(
                OutboxDispatchResult.FailureRecorded,
                await dispatcher.DispatchNextAsync(connection, Token)
            );

        await using var reading = await harness.BeginAsync();
        var store = harness.OutboxDeadLetters;
        var first = await store.ListAsync(reading.Transaction, Route, new(PageSize: 2), Token);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        var second = await store.ListAsync(
            reading.Transaction,
            Route,
            new(PageSize: 2, After: first.NextCursor),
            Token
        );
        var last = Assert.Single(second.Items);
        Assert.Null(second.NextCursor);

        var all = await store.ListAsync(reading.Transaction, Route, new(PageSize: 3), Token);
        Assert.Equal(
            all.Items.Select(item => item.MessageId),
            first.Items.Append(last).Select(item => item.MessageId)
        );
        Assert.Null(all.NextCursor);
        Assert.Empty(
            (
                await store.ListAsync(
                    reading.Transaction,
                    Route,
                    new(FailureCode: "billing.other"),
                    Token
                )
            ).Items
        );
        Assert.Equal(
            last.MessageId,
            (await store.GetAsync(reading.Transaction, Route, last.MessageId, Token))?.MessageId
        );
        await reading.CommitAsync();
    }

    [Fact]
    public async Task InboxDeadLettersPageInDeadLetterOrderAfterTheContinuation()
    {
        await using var harness = await HarnessAsync();
        await using (var transaction = await harness.BeginAsync())
        {
            for (int index = 0; index < 3; index++)
                await harness.Inbox.ReceiveAsync(
                    transaction.Transaction,
                    Subscription,
                    Incoming(),
                    Token
                );
            await transaction.CommitAsync();
        }

        var processor = harness.Processor(_ => new DeadLetterEveryInboxFailure());
        var handler = new InvoiceHandler(harness) { Failing = true };
        for (int index = 0; index < 3; index++)
        {
            await using var transaction = await harness.BeginAsync();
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

        await using var reading = await harness.BeginAsync();
        var store = harness.InboxDeadLetters;
        var first = await store.ListAsync(
            reading.Transaction,
            Subscription,
            Producer,
            new(PageSize: 2),
            Token
        );
        Assert.Equal(2, first.Items.Count);
        var second = await store.ListAsync(
            reading.Transaction,
            Subscription,
            Producer,
            new(PageSize: 2, After: first.NextCursor),
            Token
        );
        var last = Assert.Single(second.Items);
        Assert.Null(second.NextCursor);

        var all = await store.ListAsync(
            reading.Transaction,
            Subscription,
            Producer,
            new(PageSize: 3),
            Token
        );
        Assert.Equal(
            all.Items.Select(item => item.MessageId),
            first.Items.Append(last).Select(item => item.MessageId)
        );
        Assert.Empty(
            (
                await store.ListAsync(
                    reading.Transaction,
                    Subscription,
                    "other-producer",
                    new(),
                    Token
                )
            ).Items
        );
        Assert.Equal(
            last.ReceiptId,
            (
                await store.GetAsync(
                    reading.Transaction,
                    Subscription,
                    Producer,
                    last.MessageId,
                    Token
                )
            )?.ReceiptId
        );
        await reading.CommitAsync();
    }
}
