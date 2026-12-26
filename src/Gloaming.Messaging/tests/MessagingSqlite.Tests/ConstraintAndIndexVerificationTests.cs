using Gloaming.Messaging.StorageBehaviour;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, the collation, order and conflict clause of a key.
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

    // Such a key drops or replaces a duplicate, or ends the caller's transaction, where the stores
    // expect it to be refused. ABORT is SQLite's default.
    [Theory]
    [InlineData("REPLACE", 1)]
    [InlineData("ignore", 1)]
    [InlineData("ROLLBACK", 1)]
    [InlineData("FAIL", 1)]
    [InlineData("ABORT", 0)]
    public async Task AnyUniqueKey_WithAConflictClause_FailsVerificationByItsColumnsUnlessItAborts(
        string action,
        int differences
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        int keys = 0;
        foreach (var ddl in harness.Texts)
        {
            int lines = KeyLines(ddl.Create(harness.NewTables(ddl))).Count();
            for (int index = 0; index < lines; index++)
            {
                var tables = harness.NewTables(ddl);
                string sql = ddl.Create(tables);
                string line = KeyLines(sql).ElementAt(index);
                string[] found = await harness.DifferencesAsync(
                    ddl,
                    tables,
                    sql.Replace(
                        line,
                        $"{line.TrimEnd(',')} ON CONFLICT {action}{(line.EndsWith(',') ? "," : "")}",
                        StringComparison.Ordinal
                    )
                );

                Assert.Equal(differences, found.Length);
                Assert.All(found, difference =>
                {
                    Assert.Contains(
                        line.Contains("PRIMARY KEY", StringComparison.Ordinal)
                            ? "primary key"
                            : "UNIQUE",
                        difference,
                        StringComparison.Ordinal
                    );
                    Assert.Contains(
                        "ON CONFLICT " + action.ToUpperInvariant(),
                        difference,
                        StringComparison.Ordinal
                    );
                });
                keys++;
            }
        }

        Assert.NotEqual(0, keys);

        static IEnumerable<string> KeyLines(string sql) =>
            sql.Split('\n')
                .Where(line =>
                    line.Contains("PRIMARY KEY", StringComparison.Ordinal)
                    || line.TrimEnd(',').EndsWith(" UNIQUE", StringComparison.Ordinal)
                );
    }

    // The clause belongs to NOT NULL here, and the key still refuses a duplicate.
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

    // An existing table can take a unique index and no unique constraint.
    [Fact]
    public async Task UniqueIndex_InPlaceOfTheUniqueConstraint_PassesVerification()
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var table = new StorageTable("main", "due");
        await harness.ExecuteAsync(
            SqliteMessagingSchema
                .CreateDueIntentTableSql(table)
                .Replace(" UNIQUE", "", StringComparison.Ordinal)
                + "CREATE UNIQUE INDEX own ON due (message_id);"
        );

        await SqliteMessagingSchema.VerifyDueIntentTableAsync(harness.Connection, table, Token);
    }
}
