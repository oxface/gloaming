using System.Text.Json;
using System.Text.RegularExpressions;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The plans SQL Server caches and chooses for the outbox statements.
public sealed class PlanTests(SqlServerFixture sqlServer) : SqlServerProof(sqlServer)
{
    // Text parameters are declared nvarchar(4000), or nvarchar(max) past 4,000 characters, never
    // with the value's own length, so enqueues of different lengths share a cached plan.
    [Fact]
    public async Task Enqueues_OfDifferentLengths_ShareOneCachedPlanOnEachSideOf4000Characters()
    {
        var table = new StorageTable("billing", "plans_" + Guid.NewGuid().ToString("N"));
        await ExecuteAsync(SqlServerMessagingSchema.CreateOutboxTableSql(table));
        var outbox = new SqlServerOutbox<Billing>(table);

        foreach (int length in new[] { 3, 39, 4000 })
            await EnqueueAsync(outbox, length);
        Assert.Equal(1, await CachedInsertPlansAsync(table));

        // The payload declares nvarchar(max) past 4,000 characters: one more plan, whatever the
        // length.
        foreach (int length in new[] { 4001, 9000 })
            await EnqueueAsync(outbox, length);
        Assert.Equal(2, await CachedInsertPlansAsync(table));
    }

    // Retention keeps dispatched rows, so a backlog read that scanned them would cost the
    // retained history on every poll. The pending and dead-letter counts each read their filtered
    // index, which includes the filter columns: without them SQL Server cannot prove a row meets
    // the filter and scans the clustered index instead (12,298 against 226 logical reads in the
    // measurement in the PR).
    [Fact]
    public async Task BacklogRead_ByItsSqlServerPlan_UsesThePendingAndDeadLetterIndexesOnly()
    {
        await ExecuteAsync(
            """
            INSERT INTO billing."outbox]messages" (message_id, route_key, message_name, schema_version, payload, attempts, dispatched_at)
            SELECT NEWID(), N'billing.invoiced', N'billing.invoiced', 1, N'{}', 1, SYSDATETIMEOFFSET()
            FROM (SELECT TOP (20000) 1 AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            INSERT INTO billing."outbox]messages" (message_id, route_key, message_name, schema_version, payload, attempts)
            SELECT NEWID(), CASE WHEN n % 2 = 0 THEN N'billing.invoiced' ELSE N'billing.other' END, N'billing.invoiced', 1, N'{}', 0
            FROM (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            INSERT INTO billing."outbox]messages" (message_id, route_key, message_name, schema_version, payload, attempts,
                failure_count, failures_since_redrive, last_failed_at, last_failure_code, dead_lettered_at)
            SELECT NEWID(), N'billing.invoiced', N'billing.invoiced', 1, N'{}', 1, 1, 1, SYSDATETIMEOFFSET(), N'failed', SYSDATETIMEOFFSET()
            FROM (SELECT TOP (3) 1 AS n FROM sys.all_objects) AS rows;
            UPDATE STATISTICS billing."outbox]messages" WITH FULLSCAN;
            ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;
            """
        );

        OutboxBacklogSnapshot backlog;
        await using (var transaction = await Harness.BeginAsync())
            backlog = await Harness.BacklogAsync(transaction.Transaction, Route);
        Assert.Equal(1000, backlog.Pending);
        Assert.Equal(3, backlog.DeadLetters);

        // The plan cache is instance-wide and every proof database runs the same statement text,
        // so read only the plan compiled in this proof's database, and exclude this query itself.
        await using var plan = Harness.Reads.CreateCommand();
        plan.CommandText = """
            SELECT CAST(compiled.query_plan AS nvarchar(max))
            FROM (
                SELECT DISTINCT stats.plan_handle
                FROM sys.dm_exec_query_stats AS stats
                CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS statement
                WHERE CHARINDEX(N'DECLARE @at datetimeoffset(7)', statement.text) > 0
                    AND CHARINDEX(N'dm_exec_query_stats', statement.text) = 0
            ) AS cached
            CROSS APPLY sys.dm_exec_query_plan(cached.plan_handle) AS compiled
            WHERE compiled.dbid = DB_ID()
            """;
        var plans = new List<string>();
        await using (var reader = await plan.ExecuteReaderAsync(Token))
        {
            while (await reader.ReadAsync(Token))
            {
                plans.Add(reader.GetString(0));
            }
        }
        string xml = Assert.Single(plans);
        string[] read = Regex
            .Matches(xml, "<Object [^>]*Index=\"([^\"]+)\"")
            .Select(match => match.Groups[1].Value)
            .ToArray();
        Assert.Equal(["[ix_pending]", "[ix_dead_letters]"], read);
    }

    // Enqueues a message whose payload text has the given length, with a route key and metadata
    // whose lengths vary too.
    private async Task EnqueueAsync(SqlServerOutbox<Billing> outbox, int payloadLength)
    {
        string suffix = new('x', payloadLength % 50);
        var message = new OutgoingMessage(
            Guid.NewGuid(),
            Route + suffix,
            Route + suffix,
            1,
            JsonSerializer.SerializeToElement(new string('a', payloadLength - 2)),
            "tenant" + suffix,
            "correlation" + suffix
        );
        Assert.Equal(payloadLength, message.Payload.GetRawText().Length);

        await using var transaction = await Harness.BeginAsync();
        await outbox.EnqueueAsync(transaction.Transaction, message, Token);
        await transaction.CommitAsync();
    }

    // The cached plans of the INSERT into this test's own table; each declaration of the
    // statement's parameters is a separate entry.
    private async Task<int> CachedInsertPlansAsync(StorageTable table)
    {
        await using var command = Harness.Reads.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sys.dm_exec_query_stats AS stats
            CROSS APPLY sys.dm_exec_sql_text(stats.sql_handle) AS statement
            WHERE CHARINDEX(@insert, statement.text) > 0
            """;
        command.Parameters.Add(
            new SqlParameter("insert", $"INSERT INTO [{table.Schema}].[{table.Name}]")
        );
        return (int)(await command.ExecuteScalarAsync(Token))!;
    }
}
