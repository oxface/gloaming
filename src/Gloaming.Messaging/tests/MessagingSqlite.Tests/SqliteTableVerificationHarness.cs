using System.Data.Common;
using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// SQLite's part of the table verification cases.
internal sealed class SqliteTableVerificationHarness(
    string connectionString,
    SqliteConnection connection
) : TableVerificationHarness
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

    public static async Task<SqliteTableVerificationHarness> CreateAsync()
    {
        string connectionString = SqliteBilling.NewDatabase();
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(Token);
        var harness = new SqliteTableVerificationHarness(connectionString, connection);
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
        [Regex.Replace(definition, @"^\w+", "ANY")];

    public override string? OtherCollation(string definition) =>
        definition.StartsWith("TEXT", StringComparison.Ordinal)
            ? "TEXT COLLATE NOCASE" + definition["TEXT".Length..]
            : null;

    protected override StorageTable Table(int number) => new("main", $"verified\"{number}");

    public override string UniqueRole => "due intents";

    // The index is in the table's own database, which its name says and ON does not.
    public override string WithOtherUniqueForm(string sql)
    {
        string table = new DdlText(sql)
            .QuotedTables()
            .First()
            .Replace("\"main\".", "", StringComparison.Ordinal);
        return sql.Replace(
                "message_id TEXT NOT NULL UNIQUE",
                "message_id TEXT NOT NULL",
                StringComparison.Ordinal
            ) + $"\nCREATE UNIQUE INDEX own ON {table} (message_id);";
    }

    // The text with the conflict clause on one of its keys, for each key, and the key's kind.
    public static IEnumerable<(string Sql, string Kind)> KeysWithConflictClause(
        string sql,
        string action
    ) =>
        from line in sql.Split('\n')
        let isPrimary = line.Contains("PRIMARY KEY", StringComparison.Ordinal)
        where isPrimary || line.TrimEnd(',').EndsWith(" UNIQUE", StringComparison.Ordinal)
        select (
            sql.Replace(
                line,
                $"{line.TrimEnd(',')} ON CONFLICT {action}{(line.EndsWith(',') ? "," : "")}",
                StringComparison.Ordinal
            ),
            isPrimary ? "primary key" : "UNIQUE"
        );

    // With a write-ahead log a reader needs no lock that a writer holds. The driver retries a
    // locked statement until its timeout.
    public override Task BoundWaitsAsync()
    {
        connection.DefaultTimeout = 1;
        return ExecuteAsync("PRAGMA journal_mode = WAL");
    }

    // SQLite locks the whole database, and without a write-ahead log a reader waits too.
    public override async Task<DbConnection> HoldVerificationAsync(string quotedTable) =>
        await SqliteLockWait.HoldDatabaseAsync(connection, Token);

    public override Task CancelOnceItWaitsAsync(
        Func<Task> verification,
        CancellationTokenSource caller
    ) => SqliteLockWait.CancelOnceItRetriesAsync(connection, verification, caller);

    // The driver waits in the calling thread until SQLITE_BUSY (5) ends the statement.
    public override bool IsWaitFailure(Exception? failure) =>
        failure is SqliteException { SqliteErrorCode: 5 };

    public override async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync();
        SqliteBilling.DeleteDatabase(connectionString);
    }
}
