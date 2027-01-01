using System.Data.Common;
using System.Text.Json;
using Gloaming.Agents.Behaviour;
using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Agents.Postgres.Tests;

// The plan of a removal with the index that the package's README shows.
public sealed class PostgresTranscriptRemovalPlanTests(PostgreSqlFixture postgres)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // Twenty conversations in each of four partitions; a quarter of the entries is old. The payloads
    // have a width at which looking up a batch costs less than reading the table.
    [Theory]
    [InlineData(10)]
    [InlineData(100)]
    public async Task Removal_WithTheDocumentedIndex_ReadsOnlyItsBatchOfOldEntries(int batchSize)
    {
        var provider = new PostgreSqlDatabase(postgres);
        string connection = await IndexedTranscriptContext.CreateAsync(provider, Token);
        await using (var session = new NpgsqlConnection(connection))
        {
            await session.OpenAsync(Token);
            await using var seed = new NpgsqlCommand(
                """
                INSERT INTO documents.conversation_entries
                    (partition_key, conversation_key, id, sequence, type, schema_version, payload, occurred_at)
                SELECT partition, 'c' || n % 20, gen_random_uuid(), n / 20 + 1, 'message', 1, repeat('1', 1000),
                    timestamptz '2026-01-01Z' + n * interval '1 minute'
                FROM generate_series(0, 3999) AS n, unnest(ARRAY['demo', 'b', 'c', 'd']) AS partition;
                ANALYZE documents.conversation_entries;
                """,
                session
            );
            await seed.ExecuteNonQueryAsync(Token);
        }

        List<JsonElement> reads = [];
        await IndexedTranscriptContext.ExplainRemovalAsync(
            provider,
            connection,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(1000),
            batchSize,
            async command => Collect(await PlanAsync(command), reads),
            Token
        );

        Assert.Equal(3, reads.Count);
        Assert.All(reads, read =>
        {
            Assert.StartsWith(
                "Index",
                read.GetProperty("Node Type").GetString(),
                StringComparison.Ordinal
            );
            Assert.Equal(
                batchSize,
                read.GetProperty("Actual Rows").GetDouble()
                    * read.GetProperty("Actual Loops").GetDouble()
            );
            Assert.False(read.TryGetProperty("Rows Removed by Filter", out _));
        });
        var old = Assert.Single(reads, read =>
            read.GetProperty("Index Name").GetString() == IndexedTranscriptContext.Index
        );
        Assert.Contains(
            "occurred_at <",
            old.GetProperty("Index Cond").GetString(),
            StringComparison.Ordinal
        );
    }

    private static async Task<JsonElement> PlanAsync(DbCommand command)
    {
        command.CommandText = "EXPLAIN (ANALYZE, FORMAT JSON) " + command.CommandText;
        using var document = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(Token))!);
        return document.RootElement[0].GetProperty("Plan").Clone();
    }

    // Every node that reads the table or one of its indexes; the node that deletes reads neither.
    private static void Collect(JsonElement node, List<JsonElement> reads)
    {
        if (
            node.TryGetProperty("Relation Name", out _)
            && node.GetProperty("Node Type").GetString() != "ModifyTable"
        )
            reads.Add(node);

        if (node.TryGetProperty("Plans", out var children))
            foreach (var child in children.EnumerateArray())
                Collect(child, reads);
    }
}
