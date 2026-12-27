using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, the collation and order of a key, and a conflict clause that changes no
// refusal.
public sealed class ConstraintAndIndexVerificationTests : ConstraintAndIndexVerificationBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqliteTableVerificationHarness.CreateAsync();

    // The key's columns are the same, but it refuses a key that differs only in case.
    [Theory]
    [InlineData("producer_key, message_id)", "producer_key COLLATE NOCASE, message_id)", "NOCASE")]
    [InlineData("producer_key, message_id)", "producer_key DESC, message_id)", "producer_key")]
    public async Task PrimaryKey_WithAnotherCollationOrOrder_FailsVerificationByItsColumns(
        string key,
        string other,
        string name
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var ddl = harness.Texts.Single(text => text.Role == "inbox");
        var tables = harness.NewTables(ddl);

        string difference = Assert.Single(
            await harness.DifferencesAsync(
                ddl,
                tables,
                ddl.Create(tables).Replace(key, other, StringComparison.Ordinal)
            )
        );

        Assert.Contains("primary key", difference, StringComparison.Ordinal);
        Assert.Contains(name, difference, StringComparison.Ordinal);
    }

    // ABORT is SQLite's default.
    [Fact]
    public async Task AnyUniqueKey_ThatAbortsOnConflict_PassesVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        foreach (var ddl in harness.Texts)
        {
            int count = Keys(ddl.Create(harness.NewTables(ddl))).Count();
            Assert.NotEqual(0, count);
            for (int index = 0; index < count; index++)
            {
                var tables = harness.NewTables(ddl);
                string sql = Keys(ddl.Create(tables)).ElementAt(index).Sql;

                Assert.Empty(await harness.DifferencesAsync(ddl, tables, sql));
            }
        }

        static IEnumerable<(string Sql, string Kind)> Keys(string sql) =>
            SqliteTableVerificationHarness.KeysWithConflictClause(sql, "ABORT");
    }

    // The clause belongs to NOT NULL here, and the key before it still refuses a duplicate.
    [Fact]
    public async Task ConflictClause_OfNotNullBesideAKey_PassesVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var table = new StorageTable("main", "due");
        await harness.ExecuteAsync(
            SqliteMessagingSchema
                .CreateDueIntentTableSql(table)
                .Replace(
                    "TEXT NOT NULL UNIQUE",
                    "TEXT UNIQUE NOT NULL ON CONFLICT IGNORE",
                    StringComparison.Ordinal
                )
        );

        await SqliteMessagingSchema.VerifyDueIntentTableAsync(harness.Connection, table, Token);
    }
}
