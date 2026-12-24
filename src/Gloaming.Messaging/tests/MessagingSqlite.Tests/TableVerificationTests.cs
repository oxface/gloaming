using System.Data.Common;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// The table verification suite on SQLite, and what only SQLite has: stored statement text, table
// options and one write lock per database.
public sealed class TableVerificationTests : TableVerificationBehaviour
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await Harness.CreateAsync();

    // SQLite quotes a renamed column in the stored checks and index predicates, and comments and
    // spacing stay as they were written.
    [Fact]
    public async Task StoredText_InAnotherSpelling_PassesVerification()
    {
        await using var harness = await Harness.CreateAsync();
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

    [Theory]
    [InlineData(") STRICT;", ");", "STRICT")]
    [InlineData(") STRICT;", ") STRICT, WITHOUT ROWID;", "WITHOUT ROWID")]
    public async Task TableOption_MissingOrAdded_FailsVerificationByItsName(
        string option,
        string other,
        string name
    )
    {
        await using var harness = await Harness.CreateAsync();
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
        await using var harness = await Harness.CreateAsync();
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
        await using var harness = await Harness.CreateAsync();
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
        await using var harness = await Harness.CreateAsync();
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

    // SQLite folds only ASCII letters, so these two names are different columns.
    [Fact]
    public async Task OwnColumns_NamedOutsideAscii_PassVerificationWithTheirDefaults()
    {
        await using var harness = await Harness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        await harness.ExecuteAsync(
            SqliteMessagingSchema.CreateOutboxTableSql(table)
                + """
                ALTER TABLE outbox ADD COLUMN "Ünit" TEXT NOT NULL DEFAULT 'x';
                ALTER TABLE outbox ADD COLUMN "ünit" TEXT NOT NULL DEFAULT 'y';
                """
        );

        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, table, Token);
    }

    // An existing table can take a unique index and no unique constraint.
    [Fact]
    public async Task UniqueIndex_InPlaceOfTheUniqueConstraint_PassesVerification()
    {
        await using var harness = await Harness.CreateAsync();
        var table = new StorageTable("main", "due");
        await harness.ExecuteAsync(
            SqliteMessagingSchema
                .CreateDueIntentTableSql(table)
                .Replace(" UNIQUE", "", StringComparison.Ordinal)
                + "CREATE UNIQUE INDEX own ON due (message_id);"
        );

        await SqliteMessagingSchema.VerifyDueIntentTableAsync(harness.Connection, table, Token);
    }

    // The verification waits for no writer and holds none up: the other connection has the write
    // lock before, during and after it.
    [Fact]
    public async Task OpenWriter_OnAnotherConnection_DoesNotBlockTheVerification()
    {
        await using var harness = await Harness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        await harness.ExecuteAsync(
            "PRAGMA journal_mode = WAL;" + SqliteMessagingSchema.CreateOutboxTableSql(table)
        );
        await using var writer = new SqliteConnection(harness.ConnectionString);
        await writer.OpenAsync(Token);
        await using var transaction = writer.BeginTransaction();
        await using var write = writer.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = "CREATE TABLE written (id INTEGER)";
        await write.ExecuteNonQueryAsync(Token);

        ((SqliteConnection)harness.Connection).DefaultTimeout = 1;
        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, table, Token);

        await transaction.CommitAsync(Token);
    }

    [Fact]
    public async Task ReadOnlyFile_WithAMatchingTable_PassesVerification()
    {
        await using var harness = await Harness.CreateAsync();
        var table = new StorageTable("main", "outbox");
        await harness.ExecuteAsync(SqliteMessagingSchema.CreateOutboxTableSql(table));
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder(harness.ConnectionString)
            {
                Mode = SqliteOpenMode.ReadOnly,
            }.ConnectionString
        );
        await connection.OpenAsync(Token);

        await SqliteMessagingSchema.VerifyOutboxTableAsync(connection, table, Token);
    }

    // A schema is a database on the connection, and its table is the one that is compared.
    [Fact]
    public async Task AttachedDatabase_NamedAsTheSchema_IsTheOneVerified()
    {
        await using var harness = await Harness.CreateAsync();
        var attached = new StorageTable("side", "outbox");
        await harness.ExecuteAsync("ATTACH DATABASE ':memory:' AS side");
        await harness.ExecuteAsync(
            SqliteMessagingSchema.CreateOutboxTableSql(new StorageTable("main", "outbox"))
        );

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, attached, Token)
        );
        Assert.Contains(
            "side.outbox",
            Assert.Single(failure.Message.Split('\n')[1..]),
            StringComparison.Ordinal
        );
        await harness.ExecuteAsync(SqliteMessagingSchema.CreateOutboxTableSql(attached));
        await SqliteMessagingSchema.VerifyOutboxTableAsync(harness.Connection, attached, Token);
    }

    private sealed class Harness(string connectionString, SqliteConnection connection)
        : TableVerificationHarness
    {
        public string ConnectionString => connectionString;

        public override DbConnection Connection => connection;

        public override async Task<DbConnection> OpenAsync()
        {
            var opened = new SqliteConnection(connectionString);
            await opened.OpenAsync(Token);
            return opened;
        }

        public override IReadOnlyList<VerifiedDdl> Texts { get; } =
        [
            VerifiedDdl.One(
                "outbox",
                SqliteMessagingSchema.CreateOutboxTableSql,
                SqliteMessagingSchema.VerifyOutboxTableAsync
            ),
            VerifiedDdl.One(
                "inbox",
                SqliteMessagingSchema.CreateInboxTableSql,
                SqliteMessagingSchema.VerifyInboxTableAsync
            ),
            VerifiedDdl.One(
                "due intents",
                SqliteMessagingSchema.CreateDueIntentTableSql,
                SqliteMessagingSchema.VerifyDueIntentTableAsync
            ),
            VerifiedDdl.Pair(
                "contributions",
                SqliteMessagingSchema.CreateContributionTablesSql,
                SqliteMessagingSchema.VerifyContributionTablesAsync
            ),
            VerifiedDdl.One(
                "recurrence",
                SqliteMessagingSchema.CreateRecurringIntentTableSql,
                SqliteMessagingSchema.VerifyRecurringIntentTableAsync
            ),
            VerifiedDdl.One(
                "workflows",
                SqliteMessagingSchema.CreateWorkflowTableSql,
                SqliteMessagingSchema.VerifyWorkflowTableAsync
            ),
        ];

        public override IReadOnlyList<string> AcceptedColumns { get; } =
        [
            "note TEXT",
            "region TEXT NOT NULL DEFAULT 'eu' CHECK (region <> ',(')",
            "doubled INTEGER NOT NULL GENERATED ALWAYS AS (2) VIRTUAL",
        ];

        public override string TemporaryTablesSql => "SELECT count(*) FROM temp.sqlite_master";

        public static async Task<Harness> CreateAsync()
        {
            string connectionString = SqliteBilling.NewDatabase();
            var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(Token);
            var harness = new Harness(connectionString, connection);
            // The scenarios create hundreds of tables, and none has to survive a power failure.
            await harness.ExecuteAsync("PRAGMA synchronous = OFF");
            return harness;
        }

        public override IReadOnlyList<string> AcceptedStatements(string quotedTable)
        {
            string name = quotedTable.Replace("\"main\".", "", StringComparison.Ordinal);
            return
            [
                $"CREATE INDEX {name[..^1]}_own\" ON {name} (note);",
                $"CREATE TRIGGER {name[..^1]}_noted\" AFTER INSERT ON {name} BEGIN SELECT 1; END;",
            ];
        }

        public override IEnumerable<string> OtherTypes(string definition) =>
            [Regexes.FirstWord.Replace(definition, "ANY")];

        public override string? OtherCollation(string definition) =>
            definition.StartsWith("TEXT", StringComparison.Ordinal)
                ? "TEXT COLLATE NOCASE" + definition["TEXT".Length..]
                : null;

        protected override StorageTable Table(int number) => new("main", $"verified\"{number}");

        public override async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            SqliteBilling.DeleteDatabase(connectionString);
        }
    }

    private static class Regexes
    {
        internal static System.Text.RegularExpressions.Regex FirstWord { get; } = new(@"^\w+");
    }
}
