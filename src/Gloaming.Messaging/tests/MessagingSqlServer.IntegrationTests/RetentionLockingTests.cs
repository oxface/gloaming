using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// What a retention batch waits for beside the operations that add and take work. A lock wait fails by
// itself after LockTimeout (error 1222), so that a slow run is not taken for a blocked one. The plans
// are serial: a parallel one depends on the host's processors.
public sealed class RetentionLockingTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    private const int BatchSize = 1000;
    private const string LockTimeout = "SET LOCK_TIMEOUT 5000";

    // A deadlock needs both sides to wait for each other, so this proves that neither waits. A batch
    // that scans the clustered index waits for the page of the open enqueue and keeps the pages it
    // has read; the enqueue's next message goes into one of those. False statistics make the index
    // on dispatched messages look expensive, so that SQL Server scans if the statement lets it, and
    // with this many rows it locks pages.
    [Fact]
    public async Task OutboxRetention_BesideAnOpenEnqueue_NeitherWaitsForTheOther()
    {
        await ExecuteAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1;
            INSERT INTO billing.[outbox]]messages] (message_id, route_key, message_name, schema_version, payload, attempts, dispatched_at)
            SELECT TOP (20000) NEWID(), N'{Route}', N'{Route}', 1, N'"' + REPLICATE(N'a', 200) + N'"', 1, DATEADD(hour, -1, SYSDATETIMEOFFSET())
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            UPDATE STATISTICS billing.[outbox]]messages] WITH FULLSCAN;
            UPDATE STATISTICS billing.[outbox]]messages] [ix_dispatched] WITH ROWCOUNT = 50000000, PAGECOUNT = 5000000;
            """
        );
        var now = await Harness.DatabaseNowAsync();
        await using var enqueue = await Harness.BeginAsync();
        await using var retention = await Harness.BeginAsync();
        await ExecuteAsync(LockTimeout, enqueue.Transaction);
        await ExecuteAsync(LockTimeout, retention.Transaction);
        // SQL Server orders GUIDs by their last group first: this one follows every stored message.
        await EnqueueOnAsync("ffffffff-ffff-ffff-ffff-ffffffffffff");

        Assert.Equal(
            BatchSize,
            await Harness.DeleteCompletedAsync(retention.Transaction, Route, now, BatchSize)
        );
        // And these go in between the deleted ones, while the batch is uncommitted.
        for (int index = 0; index < 16; index++)
            await EnqueueOnAsync($"00000000-0000-0000-0000-{index:x}00000000001");

        await retention.CommitAsync();
        await enqueue.CommitAsync();
        Assert.Equal(17, await CountAsync("billing.[outbox]]messages]", "dispatched_at IS NULL"));
        Assert.Equal(
            20000 - BatchSize,
            await CountAsync("billing.[outbox]]messages]", "dispatched_at IS NOT NULL")
        );

        Task EnqueueOnAsync(string id) =>
            Harness.Outbox.EnqueueAsync(
                enqueue.Transaction,
                new(new Guid(id), Route, Route, 1, Message().Payload),
                Token
            );
    }

    // The same for the inbox, where an open processing step is a third party. False statistics make an
    // index that the statement needs look expensive, so that SQL Server avoids it if the statement
    // lets it: every other way meets the pending deliveries too. The first batch runs with an
    // expensive ix_processed, the second with an expensive primary key. Retention passes what others
    // hold, so a batch that reads too much does not wait; it shows in the locks that the batch keeps,
    // which are three for each deleted receipt: its row, its primary key entry and its entry in
    // ix_processed. The open intake is of another producer, because the key range that an intake locks
    // can end at a receipt of its own lane, which the batch would pass.
    [Fact]
    public async Task InboxRetention_BesideAnOpenStepAndAnOpenIntake_LocksOnlyWhatItDeletes()
    {
        await ExecuteAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1;
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, processed_at)
            SELECT TOP (5000) N'{Subscription}', N'orders', NEWID(), N'orders.placed', 1, N'7', DATEADD(hour, -1, SYSDATETIMEOFFSET())
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            """
        );
        await ReceiveAsync(Incoming());
        await ExecuteAsync(
            """
            UPDATE STATISTICS billing.inbox WITH FULLSCAN;
            UPDATE STATISTICS billing.inbox [ix_processed] WITH ROWCOUNT = 5000, PAGECOUNT = 50000000;
            """
        );
        var now = await Harness.DatabaseNowAsync();
        await using var step = await Harness.BeginAsync();
        await using var intake = await Harness.BeginAsync();
        await using var retention = await Harness.BeginAsync();
        await ExecuteAsync(LockTimeout, intake.Transaction);
        await ExecuteAsync(LockTimeout, retention.Transaction);

        var handler = new BlockingHandler<Billing>(Harness);
        var processing = Harness
            .Processor()
            .ProcessNextAsync(step.Transaction, Subscription, handler, Token);
        InboxProcessingResult result;
        try
        {
            await handler.Entered.WaitAsync(Token);
            Assert.Equal(InboxReceiveResult.Queued, await IntakeAsync());
            await AssertBatchAsync(retention);
            // Beside the uncommitted batch too.
            Assert.Equal(InboxReceiveResult.Queued, await IntakeAsync());
        }
        finally
        {
            handler.Release();
            result = await processing;
        }

        Assert.Equal(InboxProcessingResult.Processed, result);
        await step.CommitAsync();
        await intake.CommitAsync();
        await retention.CommitAsync();

        await ExecuteAsync(
            """
            UPDATE STATISTICS billing.inbox [ix_processed] WITH ROWCOUNT = 5000, PAGECOUNT = 50;
            UPDATE STATISTICS billing.inbox [pk_inbox] WITH ROWCOUNT = 5000, PAGECOUNT = 50000000;
            ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
            """
        );
        await using var second = await Harness.BeginAsync();
        await AssertBatchAsync(second);
        await second.CommitAsync();
        Assert.Equal(
            5000 - 2 * BatchSize + 1,
            await CountAsync("billing.inbox", "processed_at IS NOT NULL")
        );
        Assert.Equal(2, await CountAsync("billing.inbox", "processed_at IS NULL"));

        async Task AssertBatchAsync(StorageTransaction transaction)
        {
            Assert.Equal(
                BatchSize,
                await Harness.DeleteProcessedAsync(
                    transaction.Transaction,
                    Subscription,
                    "orders",
                    now,
                    batchSize: BatchSize
                )
            );
            Assert.Equal(3 * BatchSize, (await HeldInboxLocksAsync(transaction.Transaction)).Rows);
        }

        Task<InboxReceiveResult> IntakeAsync() =>
            Harness.Inbox.ReceiveAsync(
                intake.Transaction,
                Subscription,
                Incoming("returns"),
                Token
            );
    }

    // With the snapshot off, a cleaner that read without a lock of its own would wait for the
    // other's deletions, and two that each wait for the other deadlock. The table has no statistics
    // yet, for which SQL Server would match the primary key entries of the whole lane, and lock
    // them, if the statement let it. The IDs are in the reverse order of the times, by which a batch
    // takes the oldest.
    [Fact]
    public async Task InboxRetention_BesideAnotherCleanerOfTheLane_DeletesTheOldestThatAreFree()
    {
        await SetReadCommittedSnapshotAsync(false);
        for (int day = 1; day <= 5; day++)
            await StoreProcessedAsync(60 - 10 * day, $"2001-01-0{day}");

        await using var first = await Harness.BeginAsync();
        await using var second = await Harness.BeginAsync();
        await ExecuteAsync(LockTimeout, second.Transaction);

        Assert.Equal(2, await DeleteAsync(first, 2));
        Assert.Equal(2, await DeleteAsync(second, 2));
        await first.RollbackAsync();
        await second.CommitAsync();

        Assert.Equal([10, 40, 50], await StoredAsync());
    }

    // A deletion locks three things, and another transaction can hold any of them. A shared lock is
    // the weakest that a deletion waits for, and an update lock would be granted beside it.
    [Fact]
    public async Task InboxRetention_ReceiptsThatAReaderHoldsByEachIndex_ArePassedWithoutWaiting()
    {
        for (int day = 1; day <= 4; day++)
            await StoreProcessedAsync(10 * day, $"2001-01-0{day}");

        await using var reader = await Harness.BeginAsync();
        await using var retention = await Harness.BeginAsync();
        await ExecuteAsync(LockTimeout, retention.Transaction);
        await HoldAsync("ix_processed", "processed_at = '2001-01-01' AND dead_lettered_at IS NULL");
        await HoldAsync("ix_received", "received_at = '2001-01-02'");
        await HoldAsync("pk_inbox", $"message_id = '{Id(30)}'");

        Assert.Equal(1, await DeleteAsync(retention, 10));
        await retention.CommitAsync();

        Assert.Equal([10, 20, 30], await StoredAsync());

        Task HoldAsync(string index, string receipt) =>
            ExecuteAsync(
                $"""
                DECLARE @id uniqueidentifier;
                SELECT @id = message_id FROM billing.inbox WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK, INDEX({index}))
                WHERE subscription_key = N'{Subscription}' AND producer_key = N'orders' AND {receipt}
                """,
                reader.Transaction
            );
    }

    // SQL Server orders these IDs as their numbers.
    private static Guid Id(int number) => new($"00000000-0000-0000-0000-{number:d12}");

    private Task StoreProcessedAsync(int id, string at) =>
        ExecuteAsync(
            $"""
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, processed_at)
            VALUES (N'{Subscription}', N'orders', '{Id(
                id
            )}', N'orders.placed', 1, N'7', '{at}', '{at}')
            """
        );

    private Task<int> DeleteAsync(StorageTransaction transaction, int batchSize) =>
        Harness.DeleteProcessedAsync(
            transaction.Transaction,
            Subscription,
            "orders",
            new(2002, 1, 1, 0, 0, 0, TimeSpan.Zero),
            batchSize: batchSize
        );

    // The numbers of the stored deliveries, after every change that is not committed yet.
    private async Task<IReadOnlyList<int>> StoredAsync()
    {
        await using var command = Harness.Reads.CreateCommand();
        command.CommandText =
            "SELECT CAST(RIGHT(CAST(message_id AS char(36)), 12) AS int) FROM billing.inbox WITH (NOLOCK) ORDER BY 1";
        await using var reader = await command.ExecuteReaderAsync(Token);
        var stored = new List<int>();
        while (await reader.ReadAsync(Token))
        {
            stored.Add(reader.GetInt32(0));
        }

        return stored;
    }
}
