using System.Data.Common;
using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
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

    public override async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync();
        SqliteBilling.DeleteDatabase(connectionString);
    }
}
