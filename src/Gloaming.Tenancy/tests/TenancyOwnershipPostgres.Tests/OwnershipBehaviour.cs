using Gloaming.Tenancy.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RelationalOwnershipConsumer;

namespace Gloaming.Tenancy.OwnershipPostgres.Tests;

public sealed class PostgresGuidOwnershipTests(PostgreSqlFixture postgres)
    : GuidOwnershipTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresJsonOwnershipTests(PostgreSqlFixture postgres)
    : JsonOwnershipTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresRelationalOwnershipTests(PostgreSqlFixture postgres)
    : RelationalOwnershipTests(new PostgreSqlDatabase(postgres));

public sealed class PostgresTextOwnerCollationTests(PostgreSqlFixture postgres)
    : TextOwnerCollationTests(new PostgreSqlDatabase(postgres));

// PostgreSQL's column types for the relational consumer: lengths, nullability and jsonb.
public sealed class PostgresRelationalColumnTests(PostgreSqlFixture postgres)
{
    [Fact]
    public async Task RelationalValues_InAnOwnedDocument_MapToNativePostgreSqlColumns()
    {
        var connection = await postgres.CreateDatabaseAsync(Token);
        await using (
            var context = new RelationalDocumentsContext(
                new DbContextOptionsBuilder().UseNpgsql(connection).Options,
                "alpha"
            )
        )
            await context.Database.EnsureCreatedAsync(Token);

        await using var native = new NpgsqlConnection(connection);
        await native.OpenAsync(Token);
        await using var command = new NpgsqlCommand(
            """
            SELECT column_name, data_type, is_nullable, character_maximum_length
            FROM information_schema.columns
            WHERE table_schema = 'inline_consumer' AND table_name = 'documents'
            ORDER BY column_name
            """,
            native
        );
        await using var reader = await command.ExecuteReaderAsync(Token);
        var columns = new Dictionary<string, (string Type, string Nullable, int? Length)>();
        while (await reader.ReadAsync(Token))
            columns.Add(
                reader.GetString(0),
                (
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetInt32(3)
                )
            );

        Assert.Equal(
            RelationalOwnershipTests.ExpectedColumns.Order(StringComparer.Ordinal),
            columns.Keys.Order(StringComparer.Ordinal)
        );
        Assert.Equal(("character varying", "NO", (int?)200), columns["Name"]);
        Assert.Equal(("text", "YES", (int?)null), columns["TechnologyContext"]);
        Assert.Equal("YES", columns["SelectionSlug"].Nullable);
        Assert.Equal("YES", columns["ReviewSlug"].Nullable);
        Assert.Equal("NO", columns["ReviewSummary"].Nullable);
        Assert.Equal("jsonb", columns["SnapshotJson"].Type);
        Assert.Equal("jsonb", columns["DefaultsJson"].Type);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
