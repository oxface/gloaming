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

    // The same for the inbox, where an open processing step is a third party. False statistics make
    // the index on processed deliveries look expensive, so that SQL Server avoids it if the statement
    // lets it: also a statement that asks for any seek, which the primary key can serve. Every other
    // index meets the pending deliveries too. The open intake is of another producer, because the key
    // range that an intake locks can end at a receipt of its own lane, and a batch that deletes that
    // one waits.
    [Fact]
    public async Task InboxRetention_BesideAnOpenStepAndAnOpenIntake_WaitsForNeither()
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
            UPDATE STATISTICS billing.inbox [ix_processed] WITH ROWCOUNT = 5000, PAGECOUNT = 5000000;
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
            Assert.Equal(
                BatchSize,
                await Harness.DeleteProcessedAsync(
                    retention.Transaction,
                    Subscription,
                    "orders",
                    now,
                    batchSize: BatchSize
                )
            );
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
        Assert.Equal(
            5000 - BatchSize + 1,
            await CountAsync("billing.inbox", "processed_at IS NOT NULL")
        );
        Assert.Equal(2, await CountAsync("billing.inbox", "processed_at IS NULL"));

        Task<InboxReceiveResult> IntakeAsync() =>
            Harness.Inbox.ReceiveAsync(
                intake.Transaction,
                Subscription,
                Incoming("returns"),
                Token
            );
    }
}
