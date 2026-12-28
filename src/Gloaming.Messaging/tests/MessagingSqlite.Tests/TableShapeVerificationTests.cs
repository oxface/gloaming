using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, what only SQLite has: stored statement text and table options.
public sealed class TableShapeVerificationTests : TableShapeVerificationBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqliteTableVerificationHarness.CreateAsync();

    // SQLite quotes a renamed column in the stored checks and index predicates, and comments and
    // spacing stay as they were written.
    [Fact]
    public async Task StoredText_InAnotherSpelling_PassesVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        string sql = SqliteMessagingSchema
            .CreateOutboxTableSql(table)
            .Replace("route_key", "destination", StringComparison.Ordinal)
            .Replace("last_failed_at", "failed_at", StringComparison.Ordinal)
            .Replace(
                "CHECK (attempts >= 0)",
                "/* CHECK (x) */ check(\n [Attempts] /* ) */ -- (\n>=0) -- CHECK (y",
                StringComparison.Ordinal
            );
        await harness.ExecuteAsync(
            $"""
            {sql}
            ALTER TABLE outbox RENAME COLUMN destination TO "route_key";
            ALTER TABLE outbox RENAME COLUMN failed_at TO "last_failed_at";
            """
        );

        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, table, Token);
    }

    // SQLite compares the names of collations without regard to case, and lists that of a key as it
    // was written.
    [Theory]
    [InlineData("producer_key TEXT", "producer_key TEXT COLLATE BINARY")]
    [InlineData("producer_key TEXT", "producer_key TEXT COLLATE Binary")]
    [InlineData("producer_key TEXT", "producer_key TEXT COLLATE 'BINARY'")]
    [InlineData("producer_key, message_id)", "producer_key COLLATE Binary, message_id)")]
    public async Task DefaultCollation_StatedInTheText_PassesVerification(
        string written,
        string stated
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var ddl = harness.Texts.Single(text => text.Role == "inbox");
        var tables = harness.NewTables(ddl);
        string sql = ddl.Create(tables);
        string other = sql.Replace(written, stated, StringComparison.Ordinal);
        Assert.NotEqual(sql, other);

        Assert.Empty(await harness.DifferencesAsync(ddl, tables, other));
    }

    // SQLite takes a string as the name of a collation, and as that of a column.
    [Theory]
    [InlineData("producer_key TEXT COLLATE 'NOCASE'")]
    [InlineData("'producer_key' TEXT COLLATE NOCASE")]
    public async Task OtherCollation_WithANameWrittenAsAString_FailsVerificationByItsColumnAndName(
        string stated
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var ddl = harness.Texts.Single(text => text.Role == "inbox");
        var tables = harness.NewTables(ddl);

        var differences = await harness.DifferencesAsync(
            ddl,
            tables,
            ddl.Create(tables).Replace("producer_key TEXT", stated, StringComparison.Ordinal)
        );

        AssertNamed(differences, "column producer_key ", "NOCASE");
    }

    [Theory]
    [InlineData(") STRICT;", ");", "STRICT")]
    [InlineData(") STRICT;", ") STRICT, WITHOUT ROWID;", "WITHOUT ROWID")]
    public async Task TableOption_MissingOrAdded_FailsVerificationByItsName(
        string option,
        string other,
        string name
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        foreach (var ddl in harness.Texts)
        {
            var tables = harness.NewTables(ddl);
            var differences = await harness.DifferencesAsync(
                ddl,
                tables,
                ddl.Create(tables).Replace(option, other, StringComparison.Ordinal)
            );

            Assert.Equal(ddl.Tables, differences.Length);
            Assert.All(differences, difference =>
                Assert.Contains(name, difference, StringComparison.Ordinal)
            );
        }
    }
}
