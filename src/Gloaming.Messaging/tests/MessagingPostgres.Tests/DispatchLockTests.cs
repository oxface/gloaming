using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// The rows that the statements of a dispatch and the inbox's lock step lock.
public sealed class DispatchLockTests(PostgreSqlFixture postgres) : StorageSuite<BillingStore>
{
    // Two claims of each size are open at once, on the statement that the dispatcher sent. Each
    // gives the next messages of the queue in order, also when PostgreSQL finds the rows with a
    // hash join, which returns them in another one. A third session can lock every row that neither
    // took.
    [Fact]
    public async Task OpenClaims_OfOneBacklog_LockOnlyTheRowsTheyTakeAndShareNone()
    {
        const int backlog = 3000;
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        await using (var fill = harness.Reads.CreateCommand())
        {
            fill.CommandText = $$"""
                INSERT INTO billing.outbox (message_id, route_key, message_name, schema_version, payload, attempts, available_at)
                SELECT gen_random_uuid(), 'route', 'name', 1, '{}', 0, clock_timestamp() - g * interval '1 second'
                FROM generate_series(1, {{backlog}}) AS g;
                ANALYZE billing.outbox;
                """;
            await fill.ExecuteNonQueryAsync(Token);
        }

        foreach (int size in new[] { 1, 10, 100, 1000 })
        {
            using var statements = new PostgresStatements(harness.Connection);
            await harness
                .Dispatcher(new RecordingPublisher { Failing = true })
                .DispatchAsync(await harness.DispatchConnectionAsync(), size, Token);
            string claim = statements.Sent("SKIP LOCKED");
            var queue = await IdsAsync(
                harness.Reads,
                "SELECT message_id FROM billing.outbox ORDER BY available_at, queued_at, message_id"
            );

            await using var first = await harness.BeginAsync();
            await using var second = await harness.BeginAsync();
            await using var third = await harness.BeginAsync();
            await using (var plan = second.Transaction.Connection!.CreateCommand())
            {
                plan.CommandText = "SET enable_nestloop = off";
                await plan.ExecuteNonQueryAsync(Token);
            }

            var taken = await ClaimAsync(first, claim);
            var next = await ClaimAsync(second, claim);
            var free = await IdsAsync(
                third.Transaction.Connection!,
                "SELECT message_id FROM billing.outbox FOR UPDATE SKIP LOCKED"
            );

            Assert.Equal(queue.Take(size), taken);
            Assert.Equal(queue.Skip(size).Take(size), next);
            Assert.Equal(queue.Skip(2 * size).Order(), free.Order());
        }
    }

    // An inbox step reads its pending index in order and stops at its size. The index orders by the
    // first two terms of the queue, so the sort by the others works in small groups and reads a
    // little past the last delivery. A sort of the whole backlog would read all of it.
    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task ProcessingStep_OverABacklog_StopsInThePendingIndexNearItsSize(int batchSize)
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        await using (var fill = harness.Reads.CreateCommand())
        {
            fill.CommandText = $$"""
                INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, available_at)
                SELECT '{{Subscription}}', 'orders', gen_random_uuid(), 'orders.placed', 1, '{}', clock_timestamp() - g * interval '1 second'
                FROM generate_series(1, 5000) AS g;
                ANALYZE billing.inbox;
                """;
            await fill.ExecuteNonQueryAsync(Token);
        }

        using var statements = new PostgresStatements(harness.Connection);
        await using (var transaction = await harness.BeginAsync())
            Assert.Equal(
                new InboxProcessingResult(batchSize, 0),
                await harness
                    .Processor()
                    .ProcessAsync(
                        transaction.Transaction,
                        Subscription,
                        new RecordingHandler<BillingStore>(),
                        batchSize,
                        Token
                    )
            );

        var plan = await PostgresStatements.PlanAsync(
            harness.Connection,
            statements.Sent("SKIP LOCKED"),
            new Dictionary<string, object> { ["subscription"] = Subscription },
            Token
        );
        var pending = Assert.Single(plan, node => node.Index is not null);
        Assert.EndsWith(
            "ON billing.inbox USING btree (subscription_key, available_at, received_at) WHERE ((processed_at IS NULL) AND (dead_lettered_at IS NULL))",
            pending.IndexDefinition
        );
        Assert.InRange(pending.Rows, batchSize, batchSize + 100);
        Assert.Equal(batchSize, Assert.Single(plan, node => node.Type == "LockRows").Rows);
    }

    // PostgreSQL keeps the lock on a row that a statement waited for and then passed over, because
    // a successor's claim had replaced the token. The first dispatch loses three of its four messages
    // to a successor while its completion waits for the row of the remaining one. The successor
    // records its failures one after another in the order of the IDs and holds the first when the
    // completion goes on. The claim order is the reverse, so a completion that locked the rows in
    // that one would hold the successor's last row and wait for its first.
    [Fact]
    public async Task Completion_BesideTheFailureRecordsOfASuccessor_EndsWithoutADeadlock()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        var messages = Enumerable.Range(0, 4).Select(Numbered).ToArray();
        var (kept, last, middle, first) = (messages[0], messages[1], messages[2], messages[3]);
        await EnqueueCommittedAsync(harness, messages);
        var now = await harness.DatabaseNowAsync();
        OutgoingMessage[] claimOrder = [kept, first, middle, last];
        for (int place = 0; place < claimOrder.Length; place++)
            await harness.SetAsync(
                harness.OutboxTable,
                claimOrder[place].MessageId,
                "available_at = @at",
                now.AddMinutes(place - 10)
            );

        // Without an index scan the completion finds its rows in the order of the heap, in which
        // the claim wrote them.
        var session = await harness.DispatchConnectionAsync();
        await using (var plan = session.CreateCommand())
        {
            plan.CommandText = "SET enable_indexscan = off; SET enable_indexonlyscan = off";
            await plan.ExecuteNonQueryAsync(Token);
        }

        // Holds the row of the message that the first dispatch keeps, from before its completion.
        await using var beforeCompletion = await harness.BeginAsync();
        // Holds the successor's second row, from before its failure records.
        await using var beforeRecords = await harness.BeginAsync();
        var completing = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    OnPublish = (message, _) =>
                        message.MessageId == kept.MessageId
                            ? LockAsync(harness, beforeCompletion, kept)
                            : Task.CompletedTask,
                }
            )
            .DispatchAsync(session, 10, Token);
        await harness.WaitForBlockedSessionAsync();
        foreach (var message in new[] { first, middle, last })
            await harness.ExpireOutboxLeaseAsync(message.MessageId);

        var recording = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    Failing = true,
                    OnPublish = (message, _) =>
                        message.MessageId == middle.MessageId
                            ? LockAsync(harness, beforeRecords, middle)
                            : Task.CompletedTask,
                },
                new OutboxPolicy<BillingStore>("stopped")
            )
            .DispatchAsync(await harness.DispatchConnectionAsync(), 10, Token);
        await PostgreSqlSessions.WaitForBlockedAsync(
            harness.Connection,
            count: 2,
            cancellationToken: Token
        );

        int released = ((NpgsqlConnection)beforeCompletion.Transaction.Connection!).ProcessID;
        await beforeCompletion.RollbackAsync();
        await WaitForTwoBlockedByOthersAsync(harness, released);
        await beforeRecords.RollbackAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 3, 0),
            await recording.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 3),
            await completing.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
    }

    // PostgreSQL orders the IDs as .NET does, on which the order of the locks of a completion and
    // of the failure records rests: byte by byte from the first digit, each byte without a sign.
    [Fact]
    public async Task MessageIds_SortedByPostgreSql_HaveTheOrderOfDotNet()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        // Every byte in turn is the highest and the lowest one of its ID.
        var ids = Enumerable
            .Range(0, 16)
            .SelectMany(place => new[] { Edge(place, 0x00, 0xFF), Edge(place, 0xFF, 0x00) })
            .Concat(Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()))
            .ToArray();

        var sorted = await IdsAsync(
            harness.Reads,
            "SELECT id FROM unnest(@ids) AS id ORDER BY id",
            ("ids", ids)
        );

        Assert.Equal(ids.Order(), sorted);

        static Guid Edge(int place, byte rest, byte one)
        {
            byte[] bytes = [.. Enumerable.Repeat(rest, 16)];
            bytes[place] = one;
            return new(bytes, bigEndian: true);
        }
    }

    // A retry changes the claim order. The first dispatch loses two of its three messages while its
    // completion waits for the row of the remaining one. A second one gives the earlier of them
    // the longer delay, so a third claims the two in reverse, with a new message between
    // them. It waits for that one's row while it records its failures.
    [Fact]
    public async Task Completion_BesideTheFailureRecordsOfAReorderedClaim_EndsWithoutADeadlock()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        var (kept, delayed, retried) = (Numbered(0), Numbered(1), Numbered(2));
        var added = Numbered(3);
        OutgoingMessage[] messages = [kept, delayed, retried];
        await EnqueueCommittedAsync(harness, messages);
        var now = await harness.DatabaseNowAsync();
        for (int place = 0; place < messages.Length; place++)
            await harness.SetAsync(
                harness.OutboxTable,
                messages[place].MessageId,
                "available_at = @at",
                now.AddMinutes(place - 10)
            );

        // Holds the row of the message that the first dispatch keeps, from before its completion.
        await using var beforeCompletion = await harness.BeginAsync();
        // Holds the row of the new message, from before the third dispatch records its failures.
        await using var beforeRecords = await harness.BeginAsync();
        var completing = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    OnPublish = (message, _) =>
                        message.MessageId == kept.MessageId
                            ? LockAsync(harness, beforeCompletion, kept)
                            : Task.CompletedTask,
                }
            )
            .DispatchAsync(await harness.DispatchConnectionAsync(), 10, Token);
        await harness.WaitForBlockedSessionAsync();
        foreach (var message in new[] { delayed, retried })
            await harness.ExpireOutboxLeaseAsync(message.MessageId);

        var delay = TimeSpan.FromMilliseconds(500);
        Assert.Equal(
            new OutboxDispatchResult(0, 2, 0),
            await harness
                .Dispatcher(
                    new RecordingPublisher { Failing = true },
                    new OutboxPolicy<BillingStore>(failure => new FailureDecision.RetryAfter(
                        failure.Message.MessageId == delayed.MessageId ? delay : TimeSpan.Zero,
                        "again"
                    ))
                )
                .DispatchAsync(await harness.DispatchConnectionAsync(), 10, Token)
        );
        await EnqueueCommittedAsync(harness, added);
        await harness.SetAsync(
            harness.OutboxTable,
            added.MessageId,
            $"""
            available_at = (
                SELECT available_at + interval '1 millisecond' FROM {harness.OutboxTable}
                WHERE message_id = '{retried.MessageId}'
            )
            """
        );
        await Task.Delay(delay, Token);

        List<Guid> claimed = [];
        var recording = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    Failing = true,
                    OnPublish = (message, _) =>
                    {
                        claimed.Add(message.MessageId);
                        return message.MessageId == added.MessageId
                            ? LockAsync(harness, beforeRecords, added)
                            : Task.CompletedTask;
                    },
                },
                new OutboxPolicy<BillingStore>("stopped")
            )
            .DispatchAsync(await harness.DispatchConnectionAsync(), 10, Token);
        await PostgreSqlSessions.WaitForBlockedAsync(
            harness.Connection,
            count: 2,
            cancellationToken: Token
        );

        Assert.Equal([retried.MessageId, added.MessageId, delayed.MessageId], claimed);
        int released = ((NpgsqlConnection)beforeCompletion.Transaction.Connection!).ProcessID;
        await beforeCompletion.RollbackAsync();
        await WaitForTwoBlockedByOthersAsync(harness, released);
        await beforeRecords.RollbackAsync();

        Assert.Equal(
            new OutboxDispatchResult(0, 3, 0),
            await recording.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 2),
            await completing.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
    }

    private static Task<List<Guid>> ClaimAsync(StorageTransaction holder, string claim) =>
        IdsAsync(
            holder.Transaction.Connection!,
            claim,
            ("token", Guid.NewGuid()),
            ("duration", TimeSpan.FromMinutes(1))
        );

    private static async Task<List<Guid>> IdsAsync(
        DbConnection session,
        string sql,
        params (string Name, object Value)[] parameters
    )
    {
        await using var command = ((NpgsqlConnection)session).CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);

        await using var reader = await command.ExecuteReaderAsync(Token);
        List<Guid> ids = [];
        while (await reader.ReadAsync(Token))
            ids.Add(reader.GetGuid(0));

        return ids;
    }

    // The completion has gone on and waits again, for a session other than the one that let it go
    // on.
    private static async Task WaitForTwoBlockedByOthersAsync(
        NpgsqlHarness<BillingStore> harness,
        int released
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = $"""
            SELECT count(*) = 2 FROM pg_stat_activity
            WHERE datname = current_database()
              AND cardinality(array_remove(pg_blocking_pids(pid), {released})) > 0
            """;
        while (await command.ExecuteScalarAsync(limit.Token) is not true)
            await Task.Delay(10, limit.Token);
    }

    private static OutgoingMessage Numbered(int number) =>
        new(new Guid(number + 1, 0, 0, new byte[8]), Route, Route, 1, Amount(), "tenant-alpha");

    private static Task LockAsync(
        StorageHarness<BillingStore> harness,
        StorageTransaction holder,
        OutgoingMessage message
    ) =>
        harness.SetAsync(
            harness.OutboxTable,
            message.MessageId,
            "revision = revision",
            transaction: holder.Transaction
        );
}
