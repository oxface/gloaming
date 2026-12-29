using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Which rows and key ranges a processing step and an intake lock on SQL Server.
public sealed class InboxLockingTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // The pending index without the order the step reads in, so every plan sorts.
    private const string PendingIndexOutOfOrder = """
        CREATE INDEX [ix_pending] ON billing.inbox (subscription_key, available_at)
        INCLUDE (received_at, producer_key, message_id, processed_at, dead_lettered_at)
        WHERE processed_at IS NULL AND dead_lettered_at IS NULL WITH (DROP_EXISTING = ON)
        """;

    // A step holds its locks for as long as the handler runs, so every other delivery it locks waits
    // for that handler. A plan that sorts did that to the whole backlog; from some thousand rows SQL
    // Server then locks the table instead. False statistics make the ordered read look expensive, so
    // that SQL Server picks such a plan if it has one. With a pending index that looks large, it
    // reads through the primary key unless the statement names the index; with a table that looks
    // large, it sorts for the lookups that an index without the included columns needs. The last
    // case has an index in another key order, which every plan has to sort, and in parallel if the
    // statement allows it.
    [Theory]
    [InlineData(false, "[ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 100000")]
    [InlineData(false, "WITH ROWCOUNT = 50000000, PAGECOUNT = 5000000")]
    [InlineData(true, "[ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 100000")]
    public async Task OpenProcessingStep_MisleadingStatistics_LocksOnlyItsDelivery(
        bool indexOutOfOrder,
        string statistics
    )
    {
        if (indexOutOfOrder)
            await ExecuteAsync(PendingIndexOutOfOrder);
        await SeedAsync(10000);
        await ExecuteAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            UPDATE STATISTICS billing.inbox WITH FULLSCAN;
            UPDATE STATISTICS billing.inbox {statistics};
            """
        );
        const string inOrder = "SELECT message_id FROM billing.inbox ORDER BY available_at OFFSET ";
        var first = await ScalarAsync<Guid>(inOrder + "0 ROWS FETCH NEXT 1 ROWS ONLY");
        var second = await ScalarAsync<Guid>(inOrder + "1 ROWS FETCH NEXT 1 ROWS ONLY");

        await AssertTwoOpenStepsAsync(first, second);
    }

    // A step that takes several, whether the backlog is much larger than the batch or about as
    // large, which SQL Server plans differently. Two are open at once, and each locks the
    // deliveries it takes, through the clustered index alone.
    [Theory]
    [InlineData(10000, 10)]
    [InlineData(10000, 100)]
    [InlineData(200, 100)]
    [InlineData(20, 10)]
    public async Task OpenLockSteps_OfSeveralDeliveries_LockOnlyTheirDeliveriesInQueueOrder(
        int pending,
        int batchSize
    )
    {
        await SeedAsync(pending);
        await ExecuteAsync("UPDATE STATISTICS billing.inbox WITH FULLSCAN");
        await AssertLockStepsAsync(batchSize);
    }

    // The same for a step that takes several, with the statistics and the index of the first test.
    // In the last case the table looks as small as the batch. SQL Server then sorts above the
    // locking read, and locks the whole backlog, unless the inner TOP keeps the sort below it.
    [Theory]
    [InlineData(false, "[ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 100000")]
    [InlineData(false, "WITH ROWCOUNT = 50000000, PAGECOUNT = 5000000")]
    [InlineData(true, "[ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 100000")]
    [InlineData(true, "WITH ROWCOUNT = 100, PAGECOUNT = 1")]
    public async Task OpenLockSteps_MisleadingStatistics_LockOnlyTheirDeliveriesInQueueOrder(
        bool indexOutOfOrder,
        string statistics
    )
    {
        if (indexOutOfOrder)
            await ExecuteAsync(PendingIndexOutOfOrder);

        await SeedAsync(10000);
        await ExecuteAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            UPDATE STATISTICS billing.inbox WITH FULLSCAN;
            UPDATE STATISTICS billing.inbox {statistics};
            """
        );
        await AssertLockStepsAsync(100);
    }

    // Deliveries stored by one statement share a received_at. A step that finds its row by that time
    // alone passes all of them and keeps an intent lock on each page, and from some thousand pages
    // SQL Server locks the table instead. Here every delivery fills a page, and the two that are due
    // first were stored last, behind all the others.
    [Fact]
    public async Task OpenProcessingStep_DeliveriesOfOneArrivalTime_LocksOnlyItsDelivery()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await ExecuteAsync(
            $"""
            DECLARE @at datetimeoffset(7) = DATEADD(hour, -1, SYSDATETIMEOFFSET());
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            SELECT TOP (7000) N'{Subscription}', N'orders', NEWID(), N'orders.placed', 1, N'"' + REPLICATE(N'a', 3000) + N'"', @at, @at
            FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            VALUES (N'{Subscription}', N'orders', '{first}', N'orders.placed', 1, N'7', @at, DATEADD(hour, -2, @at));
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            VALUES (N'{Subscription}', N'orders', '{second}', N'orders.placed', 1, N'7', @at, DATEADD(hour, -1, @at));
            """
        );

        await AssertTwoOpenStepsAsync(first, second);
    }

    // The step locks a delivery only after it read the pending index, so it checks the delivery again
    // once it holds the lock. Each case changes one of the conditions in between. The index in another
    // key order opens that gap: the step reads all of it and sorts before it locks. With the shipped
    // index the step still has the entry locked while it locks the row, and no change fits between.
    [Theory]
    [InlineData("processed_at = SYSDATETIMEOFFSET()")]
    [InlineData("available_at = '2999-01-01'")]
    [InlineData(
        "dead_lettered_at = SYSDATETIMEOFFSET(), failure_count = 1, failures_since_redrive = 1, last_failed_at = SYSDATETIMEOFFSET(), last_failure_code = N'failed'"
    )]
    public async Task ProcessingStep_DeliveryChangedAfterIndexRead_TakesTheNextDelivery(
        string change
    )
    {
        await ExecuteAsync(PendingIndexOutOfOrder);
        var changed = Incoming();
        var next = Incoming();
        await ReceiveAsync(changed);
        await ReceiveAsync(next);
        await Harness.SetAsync(
            Harness.InboxTable,
            changed.MessageId,
            "available_at = DATEADD(hour, -1, available_at)"
        );

        // Page locks on the clustered index leave the pending index readable and stop the step at its
        // row lock: with ROWLOCK, READPAST skips locked rows but waits for locked pages.
        await using var gate = await Harness.BeginAsync();
        await ExecuteAsync(
            "SET LOCK_TIMEOUT 5000; DECLARE @rows int; SELECT @rows = COUNT(payload) FROM billing.inbox WITH (XLOCK, PAGLOCK, INDEX(1))",
            gate.Transaction
        );
        var handled = new List<Guid>();
        (int Rows, int Pages) held = default;
        var step = ProcessAsync(async delivery =>
        {
            handled.Add(delivery.Message.MessageId);
            held = await HeldInboxLocksAsync(delivery.Transaction);
        });
        await Harness.WaitForBlockedSessionAsync();
        await ExecuteAsync(
            $"UPDATE billing.inbox SET {change} WHERE message_id = '{changed.MessageId}'",
            gate.Transaction
        );
        await gate.CommitAsync();

        Assert.Equal(
            InboxProcessingResult.Processed,
            await step.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(next.MessageId, Assert.Single(handled));
        Assert.Equal(1, held.Rows);
    }

    // The lock-order rule of the SQL Server inbox: the step locks its delivery's row in the clustered
    // index and never asks for the primary key entry. A redrive finds the delivery by that entry,
    // keeps it locked and waits for the row, so a step that asked for the entry would deadlock with
    // it. An operator gets here by redriving one dead letter twice.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaleRedrive_WhileAProcessingStepHoldsTheDelivery_IsNotAppliedAndLeavesTheStepItsWork(
        bool readCommittedSnapshot
    )
    {
        await SetReadCommittedSnapshotAsync(readCommittedSnapshot);
        var message = Incoming();
        await ReceiveAsync(message);
        Assert.Equal(
            InboxProcessingResult.FailureRecorded,
            await ProcessAsync(
                _ => throw new InvalidOperationException("Refused."),
                deadLetterCode: "refused"
            )
        );
        var receipt = await ScalarAsync<Guid>("SELECT receipt_id FROM billing.inbox");
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync());

        Task<DeadLetterRedriveResult>? stale = null;
        var step = await ProcessAsync(async _ =>
        {
            stale = RedriveAsync();
            await Harness.WaitForBlockedSessionAsync();
        });

        Assert.Equal(InboxProcessingResult.Processed, step);
        Assert.Equal(
            DeadLetterRedriveResult.NotApplied,
            await stale!.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(1, await CountAsync("billing.inbox", "processed_at IS NOT NULL"));
        Assert.Equal(1, await CountAsync("billing.invoices"));

        // The operator's call, with the receipt and revision of the dead letter both times.
        async Task<DeadLetterRedriveResult> RedriveAsync()
        {
            await using var transaction = await Harness.BeginAsync();
            var result = await Harness.InboxDeadLetters.RedriveAsync(
                transaction.Transaction,
                Subscription,
                message.ProducerKey,
                message.MessageId,
                receipt,
                expectedRevision: 1,
                Token
            );
            await transaction.CommitAsync();
            return result;
        }
    }

    // The same rule for any session that keeps the primary key entry of a delivery in progress, and
    // for both of the step's writes. The step's session waits for no lock, so a request for the entry
    // fails at once instead of waiting for a session that never lets go.
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ProcessingStep_WhileAnotherSessionHoldsThePrimaryKeyEntry_RecordsItsResult(
        bool readCommittedSnapshot,
        bool handlerFails
    )
    {
        await SetReadCommittedSnapshotAsync(readCommittedSnapshot);
        await ReceiveAsync(Incoming());
        string primaryKey = await ScalarAsync<string>(
            "SELECT name FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID('billing.inbox')"
        );
        await using var holder = await Harness.BeginAsync();
        await ExecuteAsync(
            $"SELECT message_id FROM billing.inbox WITH (XLOCK, ROWLOCK, INDEX([{primaryKey}]))",
            holder.Transaction
        );
        Assert.Equal((1, 1), await HeldInboxLocksAsync(holder.Transaction));

        var step = await ProcessAsync(
            async delivery =>
            {
                await ExecuteAsync("SET LOCK_TIMEOUT 0", delivery.Transaction);
                if (handlerFails)
                    throw new InvalidOperationException("Refused.");
            },
            deadLetterCode: "refused"
        );

        Assert.Equal(
            handlerFails ? InboxProcessingResult.FailureRecorded : InboxProcessingResult.Processed,
            step
        );
        await holder.RollbackAsync();
        Assert.Equal(
            1,
            await CountAsync(
                "billing.inbox",
                handlerFails ? "dead_lettered_at IS NOT NULL" : "processed_at IS NOT NULL"
            )
        );
    }

    // Documented limit: the key-range locks intake holds until commit can deadlock two
    // transactions that each take intakes of distinct identities in crossing key gaps.
    [Fact]
    public async Task Intakes_OfDistinctIdentitiesInCrossingKeyGaps_DeadlockOneTransaction()
    {
        // Producer keys order the identities: retained p100 and p200 bound the gaps.
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(Incoming("p100")));
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveAsync(Incoming("p200")));

        await using var first = await Harness.BeginAsync();
        await using var second = await Harness.BeginAsync();
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveOnAsync(first, "p050"));
        Assert.Equal(InboxReceiveResult.Queued, await ReceiveOnAsync(second, "p150"));

        // Each now intakes into the gap the other holds.
        var firstWaiting = ReceiveOnAsync(first, "p160");
        await Harness.WaitForBlockedSessionAsync();
        Assert.False(firstWaiting.IsCompleted);
        var secondWaiting = ReceiveOnAsync(second, "p060");

        var outcomes = new List<(StorageTransaction Transaction, SqlException? Failure)>();
        foreach (
            var (transaction, waiting) in new[] { (first, firstWaiting), (second, secondWaiting) }
        )
        {
            try
            {
                Assert.Equal(
                    InboxReceiveResult.Queued,
                    await waiting.WaitAsync(TimeSpan.FromSeconds(30), Token)
                );
                outcomes.Add((transaction, null));
            }
            catch (SqlException failure)
            {
                outcomes.Add((transaction, failure));
            }
        }

        var victim = Assert.Single(outcomes, outcome => outcome.Failure is not null);
        Assert.Equal(1205, victim.Failure!.Number);
        await Assert.Single(outcomes, outcome => outcome.Failure is null).Transaction.CommitAsync();
        await victim.Transaction.DisposeAsync();

        // The survivor's two intakes commit beside the retained rows; the victim's roll back.
        Assert.Equal(4, await CountAsync("billing.inbox"));

        Task<InboxReceiveResult> ReceiveOnAsync(StorageTransaction transaction, string producer) =>
            Harness.Inbox.ReceiveAsync(
                transaction.Transaction,
                Subscription,
                Incoming(producer),
                Token
            );
    }

    // One committed step in its own transaction; a failure retries at once or is dead-lettered.
    private async Task<InboxProcessingResult> ProcessAsync(
        Func<InboxDelivery, Task> handle,
        string? deadLetterCode = null
    )
    {
        await using var transaction = await Harness.BeginAsync();
        var result = await Harness
            .Processor(deadLetterCode is null ? null : new InboxPolicy<Billing>(deadLetterCode))
            .ProcessNextAsync(
                transaction.Transaction,
                Subscription,
                new InvoiceHandler<Billing>(Harness)
                {
                    AfterWrite = (delivery, _) => handle(delivery),
                },
                Token
            );
        await transaction.CommitAsync();
        return result;
    }

    // Deliveries that became available one second after another, all of them due.
    private Task SeedAsync(int pending) =>
        ExecuteAsync(
            $"""
            INSERT INTO billing.inbox (subscription_key, producer_key, message_id, message_name, schema_version, payload, received_at, available_at)
            SELECT N'{Subscription}', N'orders', NEWID(), N'orders.placed', 1, N'7', at, at
            FROM (SELECT TOP ({pending}) DATEADD(second, ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 11000, SYSDATETIMEOFFSET()) AS at
                FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            """
        );

    private async Task AssertLockStepsAsync(int batchSize)
    {
        List<Guid> queue = [];
        await using (var command = Harness.Reads.CreateCommand())
        {
            command.CommandText =
                $"SELECT TOP ({2 * batchSize}) message_id FROM billing.inbox ORDER BY available_at";
            await using var reader = await command.ExecuteReaderAsync(Token);
            while (await reader.ReadAsync(Token))
                queue.Add(reader.GetGuid(0));
        }

        await using var first = await Harness.BeginAsync();
        await using var second = await Harness.BeginAsync();
        Assert.Equal(queue[..batchSize], await LockAsync(first));
        Assert.Equal(queue[batchSize..], await LockAsync(second));
        Assert.Equal(batchSize, (await HeldInboxLocksAsync(first.Transaction)).Rows);
        Assert.Equal(batchSize, (await HeldInboxLocksAsync(second.Transaction)).Rows);

        Task<IReadOnlyList<Guid>> LockAsync(StorageTransaction transaction) =>
            InboxLockStep
                .LockAsync(
                    Harness.Processor(),
                    transaction.Transaction,
                    Subscription,
                    batchSize,
                    Token
                )
                .WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    // Two steps are open at once, the second inside the first one's handler, so it passes a delivery
    // that is held. Each must take the next delivery and lock only that one.
    private async Task AssertTwoOpenStepsAsync(Guid first, Guid second)
    {
        var handled = new List<Guid>();
        var held = new List<(int Rows, int Pages)>();
        async Task RecordAsync(InboxDelivery delivery)
        {
            handled.Add(delivery.Message.MessageId);
            held.Add(await HeldInboxLocksAsync(delivery.Transaction));
        }

        Assert.Equal(
            InboxProcessingResult.Processed,
            await ProcessAsync(async delivery =>
            {
                await RecordAsync(delivery);
                Assert.Equal(
                    InboxProcessingResult.Processed,
                    await ProcessAsync(RecordAsync).WaitAsync(TimeSpan.FromSeconds(10), Token)
                );
            })
        );
        Assert.Equal([first, second], handled);
        Assert.Equal([1, 1], held.Select(locks => locks.Rows));
        // The second step can keep an intent lock on the page of the delivery it passed.
        Assert.Equal(1, held[0].Pages);
        Assert.InRange(held[1].Pages, 1, 2);
    }
}
