using Gloaming.Messaging.StorageBehaviour;
using Gloaming.StorageVerification.Sqlite.StorageAuthoring;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// Beside the shared cases, the collation and order of a key, a conflict clause that changes no
// refusal, and a foreign key that is checked only at the commit.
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

    // The check after the key has the given name. SQLite takes a dollar sign and every character outside
    // ASCII as part of a name, also a space, so none of these names holds a keyword.
    [Theory]
    [InlineData("ck_contribution_payload")]
    [InlineData("own$references")]
    [InlineData("own$deferrable")]
    [InlineData("own\U0001F600references")]
    [InlineData("own\u00A0deferrable")]
    [InlineData("own\uFEFFreferences")]
    public async Task ContributionForeignKey_ThatIsDeferred_FailsVerificationByItsColumns(
        string check
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        var ddl = harness.Texts.Single(text => text.Role == "contributions");
        StorageTable[] tables = [new("main", "sets"), new("main", "contributions")];
        string sql = ddl.Create(tables);
        string deferred = sql.Replace(
            "REFERENCES \"sets\"",
            "REFERENCES \"sets\" DEFERRABLE INITIALLY DEFERRED",
            StringComparison.Ordinal
        );
        Assert.NotEqual(sql, deferred);
        Assert.Contains("ck_contribution_payload", deferred, StringComparison.Ordinal);
        deferred = deferred.Replace("ck_contribution_payload", check, StringComparison.Ordinal);

        AssertNamed(
            [Assert.Single(await harness.DifferencesAsync(ddl, tables, deferred))],
            "main.contributions",
            "foreign key (scope_key, work_id, generation_id) ",
            "DEFERRABLE INITIALLY DEFERRED"
        );
    }

    // SQLite ends an open comment at the end of the statement, and stores the comment with an index.
    [Theory]
    [InlineData("CREATE INDEX own ON live (state) WHERE state = 1 /* open")]
    [InlineData("CREATE INDEX own ON live (state) WHERE state = 1 /* closed */")]
    [InlineData("CREATE INDEX own ON live (state) WHERE state = 1 -- line")]
    public async Task Index_WithACommentAtItsEnd_PassesVerification(string index)
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        await harness.ExecuteAsync("CREATE TABLE live (state INTEGER) STRICT");
        await harness.ExecuteAsync(index);
        var verification = new SqliteTableVerification(
            "sample",
            "main",
            "live",
            "CREATE TABLE temp.expected (state INTEGER) STRICT; CREATE INDEX temp.needed ON expected (state) WHERE state = 1;",
            "expected"
        );

        Assert.Empty(await verification.FindDifferencesAsync(harness.Connection, Token));
    }

    // SQLite defers a key for one spelling of the clause only, and applies a clause to the last key
    // before it. The verification has to give the same answer as SQLite's own insert.
    [Theory]
    [InlineData("parent_id INTEGER REFERENCES parent", false)]
    [InlineData("parent_id INTEGER REFERENCES parent DEFERRABLE", false)]
    [InlineData("parent_id INTEGER REFERENCES parent DEFERRABLE INITIALLY IMMEDIATE", false)]
    [InlineData("parent_id INTEGER REFERENCES parent NOT DEFERRABLE INITIALLY DEFERRED", false)]
    [InlineData("parent_id INTEGER REFERENCES parent DEFERRABLE INITIALLY DEFERRED", true)]
    [InlineData("parent_id INTEGER REFERENCES parent deferrable /* x */ initially\ndeferred", true)]
    // A byte order mark is white space, unless it is inside a name.
    [InlineData("parent_id INTEGER REFERENCES parent \uFEFFDEFERRABLE INITIALLY DEFERRED", true)]
    [InlineData(
        "parent_id INTEGER REFERENCES parent \uFEFFNOT DEFERRABLE INITIALLY DEFERRED",
        false
    )]
    [InlineData(
        "parent_id INTEGER, FOREIGN KEY (parent_id) REFERENCES parent ON DELETE NO ACTION DEFERRABLE INITIALLY DEFERRED",
        true
    )]
    // Another key of the application's, before and after the one that the stores need.
    [InlineData(
        "own_id INTEGER REFERENCES parent DEFERRABLE INITIALLY DEFERRED, parent_id INTEGER REFERENCES parent",
        false
    )]
    [InlineData(
        "parent_id INTEGER REFERENCES parent, own_id INTEGER REFERENCES parent DEFERRABLE INITIALLY DEFERRED",
        false
    )]
    [InlineData(
        "parent_id INTEGER REFERENCES parent DEFERRABLE INITIALLY DEFERRED, own_id INTEGER REFERENCES parent",
        true
    )]
    public async Task ForeignKey_WithADeferClause_FailsVerificationOnlyIfSqliteDefersIt(
        string columns,
        bool deferred
    )
    {
        await using var harness = await SqliteTableVerificationHarness.CreateAsync();
        await harness.ExecuteAsync(
            $"PRAGMA foreign_keys = ON; CREATE TABLE parent (id INTEGER PRIMARY KEY) STRICT; CREATE TABLE child ({columns}) STRICT;"
        );
        var verification = new SqliteTableVerification(
            "sample",
            "main",
            "child",
            "CREATE TABLE temp.parents (id INTEGER PRIMARY KEY) STRICT; CREATE TABLE temp.expected (parent_id INTEGER REFERENCES parents) STRICT;",
            "expected"
        )
        {
            ReferencedTable = "parent",
        };

        var differences = await verification.FindDifferencesAsync(harness.Connection, Token);

        await harness.ExecuteAsync("BEGIN");
        var insert = await Record.ExceptionAsync(() =>
            harness.ExecuteAsync("INSERT INTO child (parent_id) VALUES (1)")
        );
        await harness.ExecuteAsync("ROLLBACK");
        Assert.Equal(deferred, insert is null);
        if (deferred)
            Assert.Contains(
                "foreign key (parent_id) ",
                Assert.Single(differences),
                StringComparison.Ordinal
            );
        else
        {
            Assert.IsType<SqliteException>(insert);
            Assert.Empty(differences);
        }
    }
}
