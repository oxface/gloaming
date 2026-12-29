using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Which rows an outbox claim locks under the plans SQL Server can choose for it.
public sealed class ClaimLockingTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // A claim that keeps update locks on rows it only read hides them from the other workers, which
    // then find no work. Two plans did that: one that sorts, which SQL Server chose at random while
    // it created a new table's statistics, and one that tests a selection of 16 or more routes
    // above the index read. Here a claim is held open in each case and another dispatcher, for the
    // backlog's own route, must still claim the next message.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(200)]
    public async Task OpenClaim_MisleadingStatistics_HidesNoOtherMessage(int selectedRoutes)
    {
        const string backlogRoute = "billing.refunded";
        const int rows = 200;
        // The statistics make reading the pending index in order look expensive every time: they
        // say that all rows are leased and that the index is far larger than the table.
        await ExecuteAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            INSERT INTO billing.[outbox]]messages] (message_id, route_key, message_name, schema_version, payload, attempts, lease_token, lease_until)
            SELECT NEWID(), N'{backlogRoute}', N'{backlogRoute}', 1, N'7', 0, NEWID(), '2999-01-01'
            FROM (SELECT TOP ({rows}) 1 AS n FROM sys.all_objects) AS rows;
            CREATE STATISTICS leases ON billing.[outbox]]messages] (lease_until) WITH FULLSCAN;
            UPDATE STATISTICS billing.[outbox]]messages] WITH FULLSCAN;
            UPDATE STATISTICS billing.[outbox]]messages] [ix_pending] WITH ROWCOUNT = {rows}, PAGECOUNT = 10000;
            UPDATE billing.[outbox]]messages] SET lease_token = NULL, lease_until = NULL;
            """
        );
        // The held claim takes this message: the only one of its routes, behind the whole backlog,
        // or without a selection the first in the queue.
        var taken = Message();
        await EnqueueAsync(taken);
        if (selectedRoutes == 0)
            await Harness.SetAsync(
                Harness.OutboxTable,
                taken.MessageId,
                "available_at = DATEADD(hour, -1, available_at)"
            );

        // A shared lock on the message's pending index entry lets the claim read it and stops the
        // claim when it writes, with every lock it keeps still held.
        await using var gate = await Harness.BeginAsync();
        await using (var command = gate.Transaction.Connection!.CreateCommand())
        {
            command.Transaction = gate.Transaction;
            command.CommandText = """
                SELECT message_id FROM billing.[outbox]]messages] WITH (REPEATABLEREAD, ROWLOCK, FORCESEEK(ix_pending(available_at)))
                WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND message_id = @id
                    AND available_at = @available
                """;
            command.Parameters.Add(new SqlParameter("id", taken.MessageId));
            command.Parameters.Add(
                new SqlParameter(
                    "available",
                    await ScalarAsync<DateTimeOffset>(
                        "SELECT available_at FROM billing.[outbox]]messages] WHERE message_id = @id",
                        taken.MessageId
                    )
                )
            );
            Assert.Equal(taken.MessageId, await command.ExecuteScalarAsync(Token));
        }

        var first = new RecordingPublisher();
        var claiming = await Harness.OpenAsync();
        var held = Selecting(
                first,
                selectedRoutes == 0
                    ? null
                    :
                    [
                        .. Enumerable
                            .Range(1, selectedRoutes - 1)
                            .Select(index => $"billing.unused.{index}"),
                        Route,
                    ]
            )
            .DispatchAsync(claiming, 1, Token);
        try
        {
            await Harness.WaitForBlockedSessionAsync(claiming.ServerProcessId);
            // Another session can lock every other row, in the table and in the pending index.
            foreach (string index in new[] { "1", "ix_pending" })
                Assert.Equal(
                    rows,
                    await ScalarAsync<int>(
                        $"""
                        SELECT COUNT(*) FROM billing.[outbox]]messages] WITH (INDEX({index}), UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)
                        WHERE dispatched_at IS NULL AND dead_lettered_at IS NULL AND message_id <> @id
                        """,
                        taken.MessageId
                    )
                );

            var second = new RecordingPublisher();
            Assert.Equal(
                new OutboxDispatchResult(1, 0, 0),
                await Selecting(second, [backlogRoute])
                    .DispatchAsync(await Harness.OpenAsync(), 1, Token)
                    .WaitAsync(TimeSpan.FromSeconds(10), Token)
            );
            Assert.Equal(backlogRoute, Assert.Single(second.Messages).RouteKey);
        }
        finally
        {
            await gate.RollbackAsync();
        }

        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await held.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(taken.MessageId, Assert.Single(first.Messages).MessageId);
    }

    // A claim locks its row only after it read the pending index, so the row can change in between:
    // most importantly, another worker can claim it. The claim must check the row again once it
    // holds the lock, and take the next one. Each case changes one of the conditions it checks.
    [Theory]
    [InlineData("lease_token = NEWID(), lease_until = '2999-01-01', attempts = 1")]
    [InlineData("dispatched_at = SYSDATETIMEOFFSET(), attempts = 1")]
    [InlineData("available_at = '2999-01-01'")]
    [InlineData(
        "dead_lettered_at = SYSDATETIMEOFFSET(), attempts = 1, failure_count = 1, failures_since_redrive = 1, last_failed_at = SYSDATETIMEOFFSET(), last_failure_code = N'failed'"
    )]
    public async Task Claim_RowChangedAfterIndexRead_TakesTheNextRow(string change)
    {
        // With 200 routes, a tenth of the rows selected, 2,000 rows due and 5,000 delayed, and
        // current statistics, SQL Server reads every due entry before it locks a row. If it ever
        // read row by row instead, the claim and the change below would deadlock.
        await ExecuteAsync(
            $"""
            INSERT INTO billing.[outbox]]messages] (message_id, route_key, message_name, schema_version, payload, attempts, available_at)
            SELECT NEWID(), CASE WHEN n % 10 = 1 THEN N'{Route}' ELSE N'billing.refunded' END, N'{Route}', 1, N'7', 0,
                DATEADD(second, n - 2000, SYSDATETIMEOFFSET())
            FROM (SELECT TOP (7000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            UPDATE STATISTICS billing.[outbox]]messages] WITH FULLSCAN;
            """
        );
        const string inOrder =
            $"SELECT message_id FROM billing.[outbox]]messages] WHERE route_key = N'{Route}' ORDER BY available_at OFFSET ";
        var changed = await ScalarAsync<Guid>(inOrder + "0 ROWS FETCH NEXT 1 ROWS ONLY");
        var next = await ScalarAsync<Guid>(inOrder + "1 ROWS FETCH NEXT 1 ROWS ONLY");

        // Page locks on the clustered index leave the pending index readable and stop the claim at
        // its row lock: with ROWLOCK, READPAST skips locked rows but waits for locked pages.
        await using var gate = await Harness.BeginAsync();
        await ExecuteAsync(
            "SET LOCK_TIMEOUT 5000; DECLARE @rows int; SELECT @rows = COUNT(payload) FROM billing.[outbox]]messages] WITH (XLOCK, PAGLOCK, INDEX(1))",
            gate.Transaction
        );
        var publisher = new RecordingPublisher();
        var claiming = Selecting(
                publisher,
                [Route, .. Enumerable.Range(1, 199).Select(index => $"billing.unused.{index}")]
            )
            .DispatchAsync(await Harness.OpenAsync(), 1, Token);
        await Harness.WaitForBlockedSessionAsync();
        await ExecuteAsync(
            $"UPDATE billing.[outbox]]messages] SET {change} WHERE message_id = '{changed}'",
            gate.Transaction
        );
        await gate.CommitAsync();

        Assert.Equal(
            new OutboxDispatchResult(1, 0, 0),
            await claiming.WaitAsync(TimeSpan.FromSeconds(10), Token)
        );
        Assert.Equal(next, Assert.Single(publisher.Messages).MessageId);
    }

    private IOutboxDispatcher<Billing> Selecting(
        RecordingPublisher publisher,
        string[]? routeKeys
    ) =>
        Harness.Dispatcher(
            publisher,
            options: new()
            {
                LeaseDuration = TimeSpan.FromSeconds(30),
                RetryDelay = TimeSpan.Zero,
                Routes = routeKeys is null
                    ? new OutboxRoutes.Every()
                    : new OutboxRoutes.Only(routeKeys),
            }
        );
}
