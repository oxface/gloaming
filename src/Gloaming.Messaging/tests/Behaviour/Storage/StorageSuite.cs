using System.Data.Common;
using System.Text.Json;

namespace Gloaming.Messaging.StorageBehaviour;

// What the shared storage classes have in common: the lanes and envelopes their proofs use, single
// operations in transactions of their own, and reads of the stored rows.
public abstract class StorageSuite<TStore>
{
    protected const string Route = "billing.invoiced";
    protected const string Subscription = "billing";
    protected const string Producer = "orders";

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected static JsonElement Amount() => JsonSerializer.SerializeToElement(new { amount = 7 });

    protected static OutgoingMessage Message(string route = Route) =>
        new(Guid.NewGuid(), route, Route, 1, Amount(), "tenant-alpha");

    protected static IncomingMessage Incoming(string producer = Producer) =>
        new(Guid.NewGuid(), producer, "orders.placed", 1, Amount(), "tenant-alpha");

    protected static async Task EnqueueCommittedAsync(
        StorageHarness<TStore> harness,
        params OutgoingMessage[] messages
    )
    {
        await using var transaction = await harness.BeginAsync();
        foreach (var message in messages)
            await harness.Outbox.EnqueueAsync(transaction.Transaction, message, Token);
        await transaction.CommitAsync();
    }

    // One processing step in its own transaction, committed when the step returns a result.
    protected static async Task<InboxProcessingResult> StepAsync(
        StorageHarness<TStore> harness,
        IInboxProcessor<TStore> processor,
        IInboxHandler<TStore> handler,
        CancellationToken? token = null,
        string subscription = Subscription
    )
    {
        await using var transaction = await harness.BeginAsync();
        var result = await processor.ProcessNextAsync(
            transaction.Transaction,
            subscription,
            handler,
            token ?? Token
        );
        await transaction.CommitAsync();
        return result;
    }

    // One operation in its own committed transaction.
    protected static async Task<T> ReadAsync<T>(
        StorageHarness<TStore> harness,
        Func<DbTransaction, Task<T>> operation
    )
    {
        await using var transaction = await harness.BeginAsync();
        var result = await operation(transaction.Transaction);
        await transaction.CommitAsync();
        return result;
    }

    protected static async Task<InboxReceiveResult> ReceiveCommittedAsync(
        StorageHarness<TStore> harness,
        IncomingMessage message,
        string subscription = Subscription,
        CancellationToken? token = null
    )
    {
        await using var transaction = await harness.BeginAsync();
        var result = await harness.Inbox.ReceiveAsync(
            transaction.Transaction,
            subscription,
            message,
            token ?? Token
        );
        await transaction.CommitAsync();
        return result;
    }

    protected static async Task DeadLetterAsync(
        StorageHarness<TStore> harness,
        string code,
        params IncomingMessage[] messages
    )
    {
        var processor = harness.Processor(new InboxPolicy<TStore>(code));
        var handler = new InvoiceHandler<TStore>(harness) { Failing = true };
        foreach (var message in messages)
        {
            await ReceiveCommittedAsync(harness, message);
            Assert.Equal(
                InboxProcessingResult.FailureRecorded,
                await StepAsync(harness, processor, handler)
            );
        }
    }

    // Four workers empty one backlog, each on its own connection, and publish each message once.
    protected static async Task DispatchConcurrentlyAsync(StorageHarness<TStore> harness)
    {
        const int workers = 4;
        const int messages = 200;
        // The first publications wait for each other. A worker has one open at a time, so all four hold
        // a claim at once and each publishes at least one message.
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

    // Counts what is committed, or what the given open transaction sees. Only the harness's quoted
    // table names and the suite's fixed predicates are concatenated.
    protected static async Task<long> CountAsync(
        StorageHarness<TStore> harness,
        string table,
        string? where = null,
        DbTransaction? transaction = null
    )
    {
        await using var command = (transaction?.Connection ?? harness.Reads).CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "SELECT count(*) FROM " + table + (where is null ? "" : " WHERE " + where);
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(Token),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }

    // The one retained delivery is as intake left it.
    protected static async Task AssertPendingAndUnchargedAsync(
        StorageHarness<TStore> harness,
        DbTransaction? transaction = null
    ) =>
        Assert.Equal(
            1L,
            await CountAsync(
                harness,
                harness.InboxTable,
                "processed_at IS NULL AND dead_lettered_at IS NULL AND failure_count = 0 AND revision = 0",
                transaction
            )
        );

    // The refusal RefuseWritesUnlessAsync installed.
    protected static void AssertRefusedWrite(StorageHarness<TStore> harness, Exception? failure) =>
        Assert.True(harness.IsRefusedWrite(Assert.IsAssignableFrom<DbException>(failure)));

    protected static async Task<object[]> ReadOutboxStateAsync(StorageHarness<TStore> harness)
    {
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = $"""
            SELECT lease_token, lease_until, attempts, revision, available_at, dispatched_at,
                dead_lettered_at, failure_count, failures_since_redrive, last_failed_at, last_failure_code
            FROM {harness.OutboxTable}
            """;
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.True(await reader.ReadAsync(Token));
        var values = new object[reader.FieldCount];
        reader.GetValues(values);
        Assert.False(await reader.ReadAsync(Token));
        return values;
    }

    // The given columns of one row, as the driver reads them. Only the suite's fixed names are
    // concatenated.
    protected static async Task<object[]> RowAsync(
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

    protected static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
