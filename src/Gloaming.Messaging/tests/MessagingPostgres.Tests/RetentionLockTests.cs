using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Messaging.Postgres.Tests;

// What an outbox retention batch waits for beside the operations that lock messages. A lock wait
// fails by itself after the session's lock_timeout (55P03), so that a slow run is not taken for a
// blocked one.
public sealed class RetentionLockTests(PostgreSqlFixture postgres) : StorageSuite<BillingStore>
{
    // A batch waits to complete its first message while successors dispatch the other two. It then
    // keeps the lock of one of them and wants the next. The cutoff is later than all of this. A
    // batch of retention that waited, here for the message that another session holds, would have
    // locked the last of the three by then and want the other one after it, so the two would
    // deadlock.
    [Fact]
    public async Task OutboxRetention_BesideABatchCompletionThatLostMessages_DeletesThemWithoutWaiting()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        foreach (int number in new[] { 1, 2, 3 })
            await EnqueueCommittedAsync(harness, Numbered(number));

        await using var beforeCompletion = await harness.BeginAsync();
        await using var other = await harness.BeginAsync();
        await using var retention = await harness.BeginAsync();
        var completing = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    OnPublish = (message, _) =>
                        message.MessageId == Id(1)
                            ? HoldAsync(harness, beforeCompletion, 1)
                            : Task.CompletedTask,
                }
            )
            .DispatchAsync(await harness.DispatchConnectionAsync(), 3, Token);
        await harness.WaitForBlockedSessionAsync();

        // Dispatched in this order, which is the one that retention deletes in.
        await harness.ExpireOutboxLeaseAsync(Id(3));
        await DispatchAsync(harness);
        await EnqueueCommittedAsync(harness, Numbered(4));
        await DispatchAsync(harness);
        await harness.ExpireOutboxLeaseAsync(Id(2));
        await DispatchAsync(harness);
        await HoldAsync(harness, other, 4);

        int deleted = 0;
        OutboxDispatchResult completed;
        try
        {
            deleted = await DeleteAsync(
                harness,
                retention,
                await harness.CutoffAfterCompletedWorkAsync()
            );
        }
        finally
        {
            // The completion then waits for the messages that retention has deleted. The batch ends
            // before the harness closes its connection, also when retention failed.
            await beforeCompletion.RollbackAsync();
            try
            {
                if (deleted > 0)
                    await WaitForBlockedByAsync(harness, retention);
            }
            finally
            {
                await (deleted > 0 ? retention.CommitAsync() : retention.RollbackAsync());
                completed = await completing.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }
        }

        Assert.Equal(2, deleted);
        Assert.Equal(new OutboxDispatchResult(1, 0, 2), completed);
        Assert.Equal([Id(1), Id(4)], await harness.MessageIdsInOrderAsync(harness.OutboxTable));
    }

    // The records of a batch's failures are one transaction. It waits for its first message while a
    // successor completes it, so it keeps the lock of a dispatched message, and then waits for its
    // second. Retention has the third to delete, which was dispatched after the first.
    [Fact]
    public async Task OutboxRetention_BesideFailureRecordsThatLostAMessage_PassesItWithoutWaiting()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        foreach (int number in new[] { 1, 2 })
            await EnqueueCommittedAsync(harness, Numbered(number));

        await using var successor = await harness.BeginAsync();
        await using var beforeSecond = await harness.BeginAsync();
        await using var retention = await harness.BeginAsync();
        var recording = harness
            .Dispatcher(
                new RecordingPublisher
                {
                    Failing = true,
                    OnPublish = (message, _) =>
                        message.MessageId == Id(1)
                            ? HoldAsync(harness, successor, 1)
                            : HoldAsync(harness, beforeSecond, 2),
                }
            )
            .DispatchAsync(await harness.DispatchConnectionAsync(), 2, Token);
        await harness.WaitForBlockedSessionAsync();
        await harness.SetAsync(
            harness.OutboxTable,
            Id(1),
            "dispatched_at = clock_timestamp(), lease_token = NULL, lease_until = NULL",
            transaction: successor.Transaction
        );
        await successor.CommitAsync();

        int deleted = 0;
        OutboxDispatchResult recorded;
        try
        {
            await WaitForBlockedByAsync(harness, beforeSecond);
            await EnqueueCommittedAsync(harness, Numbered(3));
            await DispatchAsync(harness);
            deleted = await DeleteAsync(
                harness,
                retention,
                await harness.CutoffAfterCompletedWorkAsync()
            );
        }
        finally
        {
            await beforeSecond.RollbackAsync();
            await (deleted > 0 ? retention.CommitAsync() : retention.RollbackAsync());
            recorded = await recording.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        Assert.Equal(1, deleted);
        Assert.Equal(new OutboxDispatchResult(0, 1, 1), recorded);
        Assert.Equal([Id(1), Id(2)], await harness.MessageIdsInOrderAsync(harness.OutboxTable));
    }

    // The IDs are in the reverse order of the times, by which a batch takes the oldest.
    [Fact]
    public async Task OutboxRetention_BesideAnotherCleanerOfTheRoute_DeletesTheOldestThatAreFree()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        var now = await harness.DatabaseNowAsync();
        for (int number = 1; number <= 5; number++)
        {
            await EnqueueCommittedAsync(harness, Numbered(number));
            await harness.SetAsync(
                harness.OutboxTable,
                Id(number),
                "attempts = 1, dispatched_at = @at",
                now.AddMinutes(-number)
            );
        }

        await using var first = await harness.BeginAsync();
        await using var second = await harness.BeginAsync();
        Assert.Equal(2, await DeleteAsync(harness, first, now, batchSize: 2));
        Assert.Equal(2, await DeleteAsync(harness, second, now, batchSize: 2));
        await first.RollbackAsync();
        await second.CommitAsync();

        Assert.Equal(
            [Id(1), Id(4), Id(5)],
            await harness.MessageIdsInOrderAsync(harness.OutboxTable)
        );
    }

    // The first batch has room for the message at its own cutoff, which it neither deletes nor may
    // keep locked: the second, with a later cutoff, would pass it.
    [Fact]
    public async Task OutboxRetention_BesideABatchWithAnEarlierCutoff_DeletesTheMessageAtThatCutoff()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        var cutoff = (await harness.DatabaseNowAsync()).AddHours(-1);
        foreach (int number in new[] { 1, 2 })
        {
            await EnqueueCommittedAsync(harness, Numbered(number));
            await harness.SetAsync(
                harness.OutboxTable,
                Id(number),
                "attempts = 1, dispatched_at = @at",
                cutoff.AddMinutes(number - 2)
            );
        }

        await using var first = await harness.BeginAsync();
        await using var second = await harness.BeginAsync();
        Assert.Equal(1, await DeleteAsync(harness, first, cutoff));
        Assert.Equal(1, await DeleteAsync(harness, second, cutoff.AddMinutes(1)));
        await first.RollbackAsync();
        await second.CommitAsync();

        Assert.Equal([Id(1)], await harness.MessageIdsInOrderAsync(harness.OutboxTable));
    }

    // A deletion waits for every lock on a row, also for the weakest, which a foreign key to the
    // table takes. So the read asks for the strongest, and passes a message that it can't have.
    [Fact]
    public async Task OutboxRetention_BesideAReaderThatHoldsAMessage_PassesItWithoutWaiting()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        foreach (int number in new[] { 1, 2 })
        {
            await EnqueueCommittedAsync(harness, Numbered(number));
            await DispatchAsync(harness);
        }

        await using var reader = await harness.BeginAsync();
        await using var retention = await harness.BeginAsync();
        await using (var hold = reader.Transaction.Connection!.CreateCommand())
        {
            hold.CommandText =
                $"SELECT FROM {harness.OutboxTable} WHERE message_id = '{Id(1)}' FOR KEY SHARE";
            await hold.ExecuteNonQueryAsync(Token);
        }

        Assert.Equal(
            1,
            await DeleteAsync(harness, retention, await harness.CutoffAfterCompletedWorkAsync())
        );
        await retention.CommitAsync();
        Assert.Equal([Id(1)], await harness.MessageIdsInOrderAsync(harness.OutboxTable));
    }

    // The batch has room for the message that waits, and must leave it to a dispatcher.
    [Fact]
    public async Task OutboxRetention_BesideADispatcher_LeavesItTheMessagesThatWait()
    {
        await using var harness = await NpgsqlHarness<BillingStore>.CreateAsync(postgres);
        await EnqueueCommittedAsync(harness, Numbered(1));
        await DispatchAsync(harness);
        await EnqueueCommittedAsync(harness, Numbered(2));

        await using var retention = await harness.BeginAsync();
        Assert.Equal(
            1,
            await DeleteAsync(harness, retention, await harness.CutoffAfterCompletedWorkAsync())
        );
        await DispatchAsync(harness);
        await retention.CommitAsync();

        Assert.Equal([Id(2)], await harness.MessageIdsInOrderAsync(harness.OutboxTable));
    }

    private static async Task<int> DeleteAsync(
        NpgsqlHarness<BillingStore> harness,
        StorageTransaction transaction,
        DateTimeOffset completedBefore,
        int batchSize = 10
    )
    {
        await using (DbCommand limit = transaction.Transaction.Connection!.CreateCommand())
        {
            limit.CommandText = "SET LOCAL lock_timeout = '5s'";
            await limit.ExecuteNonQueryAsync(Token);
        }

        return await harness.DeleteCompletedAsync(
            transaction.Transaction,
            Route,
            completedBefore,
            batchSize
        );
    }

    // Until a session waits for a lock that this one holds.
    private static async Task WaitForBlockedByAsync(
        NpgsqlHarness<BillingStore> harness,
        StorageTransaction holder
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        int session = ((NpgsqlConnection)holder.Transaction.Connection!).ProcessID;
        await using var command = harness.Reads.CreateCommand();
        command.CommandText = $"""
            SELECT EXISTS (
                SELECT FROM pg_stat_activity
                WHERE datname = current_database() AND {session} = ANY(pg_blocking_pids(pid))
            )
            """;
        while (await command.ExecuteScalarAsync(limit.Token) is not true)
            await Task.Delay(10, limit.Token);
    }

    private static async Task DispatchAsync(NpgsqlHarness<BillingStore> harness) =>
        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await harness
                .Dispatcher(new RecordingPublisher())
                .DispatchAsync(await harness.DispatchConnectionAsync(), 1, Token)
        );

    // PostgreSQL orders these IDs as their numbers.
    private static Guid Id(int number) => new(number, 0, 0, new byte[8]);

    private static OutgoingMessage Numbered(int number) =>
        new(Id(number), Route, Route, 1, Amount(), "tenant-alpha");

    private static Task HoldAsync(
        NpgsqlHarness<BillingStore> harness,
        StorageTransaction holder,
        int number
    ) =>
        harness.SetAsync(
            harness.OutboxTable,
            Id(number),
            "revision = revision",
            transaction: holder.Transaction
        );
}
