using System.Data.Common;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Gloaming.CommandReceipts.Postgres.Tests;

// Each test gets a new database in the shared container. The schema name contains a quote, so
// the store's quoting is exercised.
internal sealed class PostgresHarness(PostgreSqlFixture postgres) : ReceiptHarness
{
    internal static readonly PostgresCommandReceipts Store = new("receipt\"proof", "results");

    private string _connectionString = "";

    public override string ReceiptTable => "\"receipt\"\"proof\".results";

    public override string ClockSql => "clock_timestamp()";

    public string ConnectionString => _connectionString;

    public override async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        _connectionString = await postgres.CreateDatabaseAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE SCHEMA "receipt""proof";
            {Store.CreateTableSql()}
            CREATE TABLE effects (id text PRIMARY KEY);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    // The default level, as a caller begins it.
    public override async Task<DbTransaction> BeginAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => await connection.BeginTransactionAsync(cancellationToken);

    public override CommandReceiptStore Receipts => Store;

    public override CommandReceiptStore BudgetedReceipts(int maxTextBytes) =>
        new PostgresCommandReceipts("receipt\"proof", "results", maxTextBytes);

    public override string TableName => "results";

    public override string VerifiedName => "command-receipt table receipt\"proof.results";

    public override IReadOnlyList<BrokenReceiptTable> BrokenTables =>
        [
            new(
                "scope_key character varying(256)",
                "scope_key character varying(128)",
                "column scope_key "
            ),
            new(
                "operation character varying(128) COLLATE \"C\"",
                "operation character varying(128)",
                "column operation "
            ),
            new("operation_id uuid", "operation_id text", "column operation_id "),
            new(
                "format_version integer NOT NULL",
                "format_version integer",
                "column format_version "
            ),
            new("input text NOT NULL", "input text NOT NULL DEFAULT ''", "column input "),
            new(
                "result text NOT NULL",
                "result text NOT NULL, region text NOT NULL",
                "column region "
            ),
            new("", "", "check constraint", "format_version")
            {
                Statement =
                    $"ALTER TABLE {ReceiptTable} DROP CONSTRAINT ck_command_receipt_format_version",
            },
            new("format_version > 0", "format_version >= 0", "check constraint", "format_version"),
            new(
                "CHECK (format_version > 0)",
                "CHECK (format_version > 0) NOT ENFORCED",
                "check constraint",
                "format_version"
            ),
            new("", "", "check constraint", "format_version")
            {
                Statement =
                    $"ALTER TABLE {ReceiptTable} DROP CONSTRAINT ck_command_receipt_format_version, ADD CHECK (format_version > 0) NOT VALID",
            },
            new("PRIMARY KEY", "UNIQUE", "primary key", "scope_key", "operation_id"),
            new(
                "(scope_key, operation, operation_id)",
                "(operation_id, operation, scope_key)",
                "primary key",
                "scope_key"
            ),
        ];

    // PostgreSQL text can't hold NUL, so the version is what can't be read, past its check.
    public override string UnreadableReceiptSql =>
        $"ALTER TABLE {ReceiptTable} DROP CONSTRAINT ck_command_receipt_format_version; UPDATE {ReceiptTable} SET format_version = 0";

    public override Task VerifyTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => Store.VerifyTableAsync(connection, cancellationToken);

    public override void Register<TStore>(
        IServiceCollection services,
        string table,
        int maxTextBytes = CommandReceiptStore.DefaultMaxTextBytes
    ) => services.AddPostgresCommandReceipts<TStore>("receipt\"proof", table, maxTextBytes);

    public override Task WaitForLockWaiterAsync(CancellationToken cancellationToken) =>
        WaitForLockWaiterAsync(_connectionString, cancellationToken);

    internal static async Task WaitForLockWaiterAsync(
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(deadline.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())",
            connection
        );
        while ((long)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }
}
