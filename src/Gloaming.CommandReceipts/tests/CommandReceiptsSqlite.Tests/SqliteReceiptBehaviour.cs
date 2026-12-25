using System.Data.Common;
using Gloaming.CommandReceipts.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.CommandReceipts.Sqlite.Tests;

// Deferred is the hardest case: the store must take the write lock itself.
public sealed class SqliteReceiptBehaviour() : ReceiptBehaviour(new SqliteHarness(deferred: true));

// The default IMMEDIATE transaction holds the write lock from BEGIN, as EF begins it.
public sealed class SqliteImmediateReceiptBehaviour()
    : ReceiptBehaviour(new SqliteHarness(deferred: false));

// No container: each test gets a new database file in WAL mode, which the consumer sets.
internal sealed class SqliteHarness(bool deferred) : ReceiptHarness
{
    internal static readonly SqliteCommandReceipts Store = new("main", "receipt\"results");

    private string path = "";

    public override string ReceiptTable => "\"main\".\"receipt\"\"results\"";

    public string ConnectionString(int? timeoutSeconds = null)
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        if (timeoutSeconds is { } timeout)
            builder.DefaultTimeout = timeout;
        return builder.ConnectionString;
    }

    public override async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        path = Path.Combine(Path.GetTempPath(), $"gloaming-receipts-{Guid.NewGuid():N}.db");
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = WAL;
            {Store.CreateTableSql()}
            CREATE TABLE effects (id TEXT PRIMARY KEY) STRICT;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        await Task.CompletedTask;
        return ((SqliteConnection)connection).BeginTransaction(deferred);
    }

    public override CommandReceiptStore Receipts => Store;

    public override CommandReceiptStore BudgetedReceipts(int maxTextBytes) =>
        new SqliteCommandReceipts("main", "receipt\"results", maxTextBytes);

    public override string TableName => "receipt\"results";

    public override string VerifiedName => "command-receipt table main.receipt\"results";

    public override IReadOnlyList<BrokenReceiptTable> BrokenTables =>
        [
            new("result TEXT NOT NULL", "result TEXT NOT NULL COLLATE NOCASE", "column result "),
            new("operation_id TEXT", "operation_id BLOB", "column operation_id "),
            new(
                "format_version INTEGER NOT NULL",
                "format_version INTEGER",
                "column format_version "
            ),
            new("input TEXT NOT NULL", "input TEXT NOT NULL DEFAULT ''", "column input "),
            new(
                "result TEXT NOT NULL",
                "result TEXT NOT NULL, region TEXT NOT NULL",
                "column region "
            ),
            new(
                ",\n    CONSTRAINT ck_command_receipt_format_version CHECK (format_version > 0)",
                "",
                "check constraint",
                "format_version"
            ),
            new("format_version > 0", "format_version >= 0", "check constraint", "format_version"),
            new(
                ",\n    CONSTRAINT ck_command_receipt_id_format CHECK (operation_id GLOB replace('hhhhhhhh-hhhh-hhhh-hhhh-hhhhhhhhhhhh', 'h', '[0-9a-f]'))",
                "",
                "check constraint",
                "operation_id"
            ),
            new("PRIMARY KEY", "UNIQUE", "primary key", "scope_key", "operation_id"),
            new(
                "(scope_key, operation, operation_id)",
                "(operation_id, operation, scope_key)",
                "primary key",
                "scope_key"
            ),
            new("operation_id)", "operation_id) ON CONFLICT REPLACE", "primary key", "scope_key"),
            new(") STRICT;", ");", "STRICT"),
            new(") STRICT;", ") STRICT, WITHOUT ROWID;", "ROWID"),
        ];

    public override Task VerifyTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => Store.VerifyTableAsync(connection, cancellationToken);

    public override void Register<TStore>(
        IServiceCollection services,
        string table,
        int maxTextBytes = CommandReceiptStore.DefaultMaxTextBytes
    ) => services.AddSqliteCommandReceipts<TStore>("main", table, maxTextBytes);

    // SQLite exposes no lock waits; a blocked writer stays blocked, so a short wait shows it.
    public override Task WaitForLockWaiterAsync(CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);

    public override ValueTask DisposeAsync()
    {
        foreach (string file in new[] { path, path + "-wal", path + "-shm" })
            File.Delete(file);

        return ValueTask.CompletedTask;
    }
}
