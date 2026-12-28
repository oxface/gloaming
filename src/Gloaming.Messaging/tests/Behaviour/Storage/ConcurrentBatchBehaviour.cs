using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// Several batches on one outbox at once. They hold no transaction while they publish, so this holds on
// a database with one writer too.
public abstract class ConcurrentBatchBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Four workers empty one backlog in batches. No worker publishes before each holds a batch, so
    // four claims of several messages exist at once and share none.
    [Fact]
    public async Task Batches_ConcurrentOnOneBacklog_ShareItAndPublishEachMessageOnce()
    {
        await using var harness = await HarnessAsync();
        const int workers = 4;
        const int batchSize = 20;
        const int messages = 200;
        int holding = 0;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await EnqueueCommittedAsync(
            harness,
            [.. Enumerable.Range(0, messages).Select(_ => Message())]
        );
        var publishers = new RecordingPublisher[workers];
        var connections = new DbConnection[workers];
        for (int worker = 0; worker < workers; worker++)
        {
            int calls = 0;
            publishers[worker] = new()
            {
                OnPublish = async (_, token) =>
                {
                    if (
                        Interlocked.Increment(ref calls) == 1
                        && Interlocked.Increment(ref holding) == workers
                    )
                        together.SetResult();

                    await together.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                },
            };
            connections[worker] = await harness.DispatchConnectionAsync();
        }

        int[] published = await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(worker =>
                    Task.Run(
                        async () =>
                        {
                            // A lease no slow run can outlive: an expired one lets another worker
                            // publish again.
                            var dispatcher = harness.Dispatcher(
                                publishers[worker],
                                options: new()
                                {
                                    LeaseDuration = TimeSpan.FromHours(1),
                                    RetryDelay = TimeSpan.Zero,
                                }
                            );
                            int total = 0;
                            while (
                                await dispatcher.DispatchBatchAsync(
                                    connections[worker],
                                    batchSize,
                                    Token
                                )
                                    is { Claimed: > 0 } result
                            )
                                total += result.Published;

                            return total;
                        },
                        Token
                    )
                )
        );

        Assert.Equal(messages, published.Sum());
        Assert.Equal(messages, publishers.Sum(publisher => publisher.Messages.Count));
        Assert.Equal(
            messages,
            publishers
                .SelectMany(publisher => publisher.Messages)
                .Select(message => message.MessageId)
                .Distinct()
                .Count()
        );
        Assert.Equal(
            (long)messages,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND lease_token IS NULL AND attempts = 1"
            )
        );
    }

    // Every second lease of a batch expires while it publishes, and a second batch claims those
    // messages. Both then record at once: the first may wait for rows of the second, never the
    // reverse, and completes only what it still holds.
    [Fact]
    public async Task Batch_BesideItsSuccessor_CompletesOnlyTheMessagesItStillHolds()
    {
        await using var harness = await HarnessAsync();
        const int messages = 20;
        await EnqueueCommittedAsync(
            harness,
            [.. Enumerable.Range(0, messages).Select(_ => Message())]
        );
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstHolds = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        int open = 0;
        var first = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    OnPublish = async (_, token) =>
                    {
                        if (Interlocked.Increment(ref open) == messages)
                            firstHolds.SetResult();

                        await both.Task.WaitAsync(token);
                    },
                }
            )
            .DispatchBatchAsync(await harness.DispatchConnectionAsync(), messages, Token);
        try
        {
            await firstHolds.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
            var ids = await harness.MessageIdsInOrderAsync(harness.OutboxTable);
            for (int index = 0; index < messages; index += 2)
                await harness.ExpireOutboxLeaseAsync(ids[index]);

            int successorOpen = 0;
            var successor = await harness
                .Dispatcher(
                    new RecordingPublisher
                    {
                        OnPublish = (_, _) =>
                        {
                            if (++successorOpen == messages / 2)
                                both.SetResult();

                            return Task.CompletedTask;
                        },
                    }
                )
                .DispatchBatchAsync(await harness.DispatchConnectionAsync(), messages, Token)
                .WaitAsync(TimeSpan.FromSeconds(10), Token);

            Assert.Equal(new OutboxBatchResult(messages / 2, 0, 0), successor);
        }
        finally
        {
            both.TrySetResult();
        }

        Assert.Equal(
            new OutboxBatchResult(messages / 2, 0, messages / 2),
            await first.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(
            (long)messages,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND lease_token IS NULL AND failure_count = 0"
            )
        );
    }
}
