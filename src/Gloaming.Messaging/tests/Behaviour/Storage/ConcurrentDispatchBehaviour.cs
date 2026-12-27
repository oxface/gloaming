using System.Data.Common;

namespace Gloaming.Messaging.StorageBehaviour;

// Several dispatchers on one outbox at once. They hold no transaction while they publish, so this
// holds on a database with one writer too. What a dispatcher does beside another open transaction
// is in OutboxCompetitionBehaviour.
public abstract class ConcurrentDispatchBehaviour<TStore> : StorageSuite<TStore>
{
    // A fresh database with the outbox, inbox and invoices tables.
    protected abstract Task<StorageHarness<TStore>> HarnessAsync();

    // Four workers empty one backlog, each on its own connection, and publish each message once.
    [Fact]
    public async Task Dispatchers_ConcurrentOnOneBacklog_ShareItAndPublishEachMessageOnce()
    {
        await using var harness = await HarnessAsync();
        const int workers = 4;
        const int messages = 200;
        // The first publications wait for each other. A worker has one open at a time, so all four
        // hold a claim at once and each publishes at least one message.
        int open = 0;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new RecordingPublisher
        {
            OnPublish = async (_, token) =>
            {
                if (Interlocked.Increment(ref open) == workers)
                    together.SetResult();

                await together.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            },
        };
        await EnqueueCommittedAsync(
            harness,
            [.. Enumerable.Range(0, messages).Select(_ => Message())]
        );
        // A lease no slow run can outlive: an expired one lets another worker publish again.
        var dispatcher = harness.Dispatcher(
            publisher,
            options: new() { LeaseDuration = TimeSpan.FromHours(1), RetryDelay = TimeSpan.Zero }
        );
        var connections = new DbConnection[workers];
        for (int worker = 0; worker < workers; worker++)
            connections[worker] = await harness.DispatchConnectionAsync();

        var published = new int[workers];
        await Task.WhenAll(
            Enumerable
                .Range(0, workers)
                .Select(worker =>
                    Task.Run(
                        async () =>
                        {
                            while (
                                await dispatcher.DispatchNextAsync(connections[worker], Token)
                                == OutboxDispatchResult.Published
                            )
                                published[worker]++;
                        },
                        Token
                    )
                )
        );

        Assert.Equal(messages, publisher.Messages.Count);
        Assert.Equal(
            messages,
            publisher.Messages.Select(message => message.MessageId).Distinct().Count()
        );
        Assert.Equal(messages, published.Sum());
        Assert.Equal(
            (long)messages,
            await CountAsync(
                harness,
                harness.OutboxTable,
                "dispatched_at IS NOT NULL AND lease_token IS NULL AND attempts = 1"
            )
        );
    }
}
