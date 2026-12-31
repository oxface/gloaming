using System.Data.Common;
using System.Xml.Linq;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// The plans and the locks of a release and a retention batch on a large table. The stores don't
// return a plan, so the test takes the command that each sends and repeats it.
public sealed class DueIntentPlanTests(SqlServerFixture sqlServer) : DueIntentSuite<BillingStore>
{
    private const string PrimaryKey = "pk_due)intents";
    private const string Table = "billing.[due]]intents]";

    private static readonly XNamespace Plans =
        "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    // Half of the occurrences are closed and a quarter due, all in one scope. SQL Server chooses a
    // plan by the size of the batch and by its statistics; the false ones make the index that a
    // statement needs look expensive and the clustered one cheap, so that SQL Server avoids the first if
    // the statement lets it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReleaseAndRetention_OnALargeTable_ReadAndLockOnlyTheirBatchFromTheirIndex(
        bool falseStatistics
    )
    {
        await using var harness = await SqlServerScheduling.CreateAsync<BillingStore>(sqlServer);
        await harness.ExecuteAsync(
            $"""
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1;
            INSERT INTO {Table} (scope_key, schedule_id, occurrence_id, due_at, state, closed_at, message_id, route_key, message_name, schema_version, payload)
            SELECT N'{Scope}', NEWID(), NEWID(), DATEADD(second, n, CASE WHEN n % 4 = 1 THEN '2040-01-01' ELSE '2020-01-01' END),
                CASE WHEN n % 2 = 0 THEN 3 ELSE 1 END, CASE WHEN n % 2 = 0 THEN DATEADD(second, n, '2021-01-01') END,
                NEWID(), N'route', N'name', 1, N'"' + REPLICATE(N'a', 200) + N'"'
            FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS rows;
            UPDATE STATISTICS {Table} WITH FULLSCAN;
            """
        );
        if (falseStatistics)
            await harness.ExecuteAsync(
                $"""
                UPDATE STATISTICS {Table} [ix_pending] WITH ROWCOUNT = 10000, PAGECOUNT = 50000000;
                UPDATE STATISTICS {Table} [ix_closed] WITH ROWCOUNT = 10000, PAGECOUNT = 50000000;
                UPDATE STATISTICS {Table} [pk_due)intents] WITH ROWCOUNT = 1, PAGECOUNT = 1;
                """
            );

        foreach (int size in new[] { 1, 10, 100, 1000 })
        {
            var release = await SentAsync(harness, transaction =>
                harness.DueIntents().ReleaseAsync(transaction, Scope, Due, size, Token)
            );
            await AssertBatchAsync(
                harness,
                release,
                size,
                "[ix_pending]",
                indexReads: 2, // the list of the due occurrences, and the claim of each one's entry
                (PrimaryKey, size),
                ("ix_pending", size),
                ("ix_closed", size)
            );
            var retention = await SentAsync(harness, transaction =>
                harness.DeleteClosedAsync(transaction, Scope, Due, size)
            );
            await AssertBatchAsync(
                harness,
                retention,
                size,
                "[ix_closed]",
                indexReads: 1,
                (PrimaryKey, size),
                ("ix_closed", size),
                ("ix_message", size)
            );
        }
    }

    // The one command of an operation that rolls back.
    private static async Task<SqlCommand> SentAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        Func<DbTransaction, Task> operation
    )
    {
        List<SqlCommand> sent = [];
        await harness.RolledBackAsync(async transaction =>
        {
            using (
                new BeforeCommand(
                    command => command.Transaction == transaction,
                    command => sent.Add(command.Clone())
                )
            )
                await operation(transaction);
        });
        return Assert.Single(sent);
    }

    private static async Task AssertBatchAsync(
        SqlServerScheduling.Harness<BillingStore> harness,
        SqlCommand command,
        int size,
        string index,
        int indexReads,
        params (string Index, int Keys)[] locks
    )
    {
        await using var transaction = await harness.BeginBoundedAsync();
        command.Connection = (SqlConnection)transaction.Transaction.Connection!;
        command.Transaction = (SqlTransaction)transaction.Transaction;
        await harness.ExecuteAsync("SET STATISTICS XML ON", transaction);
        List<XElement> plans = [];
        await using (var reader = await command.ExecuteReaderAsync(Token))
            do while (await reader.ReadAsync(Token))
                if (reader.GetName(0).Contains("Showplan", StringComparison.Ordinal))
                    plans.Add(XElement.Parse(reader.GetString(0)));
            while (await reader.NextResultAsync(Token));

        await harness.ExecuteAsync("SET STATISTICS XML OFF", transaction);
        AssertSeeks(plans, size, index, indexReads);
        await harness.AssertLocksAsync(transaction, locks);
        await transaction.RollbackAsync();
    }

    // Every read of the table is a seek that returns no more rows than the batch, and the named index
    // is read as often as expected, in its order.
    private static void AssertSeeks(List<XElement> plans, int size, string index, int indexReads)
    {
        var reads = plans
            .SelectMany(plan => plan.Descendants(Plans + "RelOp"))
            .Select(step => (Step: step, Read: step.Element(Plans + "IndexScan")))
            .Where(read =>
                read.Read?.Element(Plans + "Object")?.Attribute("Table")?.Value == "[due]]intents]"
            )
            .ToArray();

        Assert.All(reads, read =>
        {
            Assert.EndsWith(
                "Seek",
                read.Step.Attribute("PhysicalOp")!.Value,
                StringComparison.Ordinal
            );
            Assert.InRange(RowsRead(read.Step), 0, size);
        });
        var ofIndex = reads
            .Where(read => read.Read!.Element(Plans + "Object")!.Attribute("Index")!.Value == index)
            .ToArray();
        Assert.Equal(indexReads, ofIndex.Length);
        Assert.All(ofIndex, read => Assert.True((bool)read.Read!.Attribute("Ordered")!));
    }

    private static long RowsRead(XElement step) =>
        step.Element(Plans + "RunTimeInformation")!
            .Elements()
            .Sum(thread =>
                (long?)thread.Attribute("ActualRowsRead")
                ?? (long?)thread.Attribute("ActualRows")
                ?? 0
            );
}
