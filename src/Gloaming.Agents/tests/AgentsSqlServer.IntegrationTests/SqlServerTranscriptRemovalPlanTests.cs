using System.Data.Common;
using System.Xml.Linq;
using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Gloaming.Agents.SqlServer.IntegrationTests;

// The plan of a removal with the index that the package's README shows.
public sealed class SqlServerTranscriptRemovalPlanTests(SqlServerFixture sqlServer)
{
    private static readonly XNamespace Plans =
        "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Twenty conversations in each of two partitions; a tenth of the entries is old. SQL Server
    // chooses by cost: for a batch that is large against its partition it reads the partition's
    // entries in the sequence index, instead of looking up each entry to delete.
    [Fact]
    public async Task Removal_WithTheDocumentedIndex_ReadsOnlyItsBatchOfOldEntries()
    {
        const int batchSize = 10;
        var provider = new SqlServerDatabase(sqlServer);
        string connection = await IndexedTranscriptContext.CreateAsync(provider, Token);
        await using (var session = new SqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var seed = new SqlCommand(
                """
                ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
                ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1;
                INSERT INTO documents.conversation_entries
                    (partition_key, conversation_key, id, sequence, type, schema_version, payload, occurred_at)
                SELECT p.name, CONCAT(N'c', n % 20), NEWID(), n / 20 + 1, N'message', 1, REPLICATE(N'1', 200),
                    DATEADD(minute, n, '2026-01-01')
                FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS n
                    FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b) AS numbers
                CROSS JOIN (VALUES (N'demo'), (N'other')) AS p (name);
                UPDATE STATISTICS documents.conversation_entries WITH FULLSCAN;
                """,
                session
            );
            await seed.ExecuteNonQueryAsync(Token);
        }

        XElement[] plans = [];
        await IndexedTranscriptContext.ExplainRemovalAsync(
            provider,
            connection,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(1000),
            batchSize,
            async command => plans = await PlansAsync(command),
            Token
        );

        var reads = plans
            .SelectMany(plan => plan.Descendants(Plans + "RelOp"))
            .Select(step =>
                (Step: step, Object: step.Element(Plans + "IndexScan")?.Element(Plans + "Object"))
            )
            .Where(read => read.Object is not null)
            .ToArray();
        Assert.Equal(3, reads.Length);
        Assert.All(reads, read =>
        {
            Assert.EndsWith(
                "Seek",
                read.Step.Attribute("PhysicalOp")!.Value,
                StringComparison.Ordinal
            );
            Assert.InRange(RowsRead(read.Step), 1, batchSize);
        });
        Assert.Single(reads, read =>
            read.Object!.Attribute("Index")!.Value == $"[{IndexedTranscriptContext.Index}]"
        );
    }

    private static async Task<XElement[]> PlansAsync(DbCommand command)
    {
        await using var setting = command.Connection!.CreateCommand();
        setting.Transaction = command.Transaction;
        setting.CommandText = "SET STATISTICS XML ON";
        await setting.ExecuteNonQueryAsync(Token);
        List<XElement> plans = [];
        await using (var reader = await command.ExecuteReaderAsync(Token))
            do while (await reader.ReadAsync(Token))
                if (reader.GetName(0).Contains("Showplan", StringComparison.Ordinal))
                    plans.Add(XElement.Parse(reader.GetString(0)));
            while (await reader.NextResultAsync(Token));

        setting.CommandText = "SET STATISTICS XML OFF";
        await setting.ExecuteNonQueryAsync(Token);
        return [.. plans];
    }

    private static long RowsRead(XElement step) =>
        step.Element(Plans + "RunTimeInformation")!
            .Elements()
            .Sum(thread =>
                (long?)thread.Attribute("ActualRowsRead") ?? (long)thread.Attribute("ActualRows")!
            );
}
