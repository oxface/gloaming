using System.Data.Common;
using Gloaming.CommandReceipts.Behaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// The schema name contains a closing bracket, so the store's quoting is exercised.
internal sealed class SqlServerHarness(
    SqlServerFixture sqlServer,
    bool readCommittedSnapshot,
    bool allowSnapshotIsolation = false
) : ReceiptHarness
{
    internal static readonly SqlServerCommandReceipts Store = new("receipt]proof", "results");

    private string _connectionString = "";

    public override string ReceiptTable => "[receipt]]proof].[results]";

    public override string ClockSql => "SYSDATETIMEOFFSET()";

    public string ConnectionString => _connectionString;

    public override async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        _connectionString = await sqlServer.CreateDatabaseAsync(
            readCommittedSnapshot,
            cancellationToken
        );
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // The classes derived for each setting prove nothing about it on a database without it.
        command.CommandText =
            "SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()";
        Assert.Equal(readCommittedSnapshot, await command.ExecuteScalarAsync(cancellationToken));
        if (allowSnapshotIsolation)
        {
            command.CommandText = "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        command.CommandText = "CREATE SCHEMA [receipt]]proof]";
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = $"""
            {Store.CreateTableSql()}
            CREATE TABLE effects (id nvarchar(64) PRIMARY KEY);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(_connectionString);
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
        new SqlServerCommandReceipts("receipt]proof", "results", maxTextBytes);

    public override string TableName => "results";

    public override string VerifiedName => "command-receipt table receipt]proof.results";

    public override IReadOnlyList<BrokenReceiptTable> BrokenTables =>
        [
            new("scope_key nvarchar(256)", "scope_key nvarchar(128)", "column scope_key "),
            new(
                "operation nvarchar(128) COLLATE Latin1_General_100_BIN2",
                "operation nvarchar(128)",
                "column operation "
            ),
            new(
                "operation_id uniqueidentifier",
                "operation_id nvarchar(36)",
                "column operation_id "
            ),
            new("format_version int NOT NULL", "format_version int", "column format_version "),
            new(
                "input nvarchar(max) NOT NULL",
                "input nvarchar(max) NOT NULL DEFAULT ''",
                "column input "
            ),
            new(
                "result nvarchar(max) NOT NULL",
                "result nvarchar(max) NOT NULL, region int NOT NULL",
                "column region "
            ),
            new("", "", "check constraint", "format_version")
            {
                Statement = $"ALTER TABLE {ReceiptTable} DROP CONSTRAINT ck_results_format_version",
            },
            new("format_version > 0", "format_version >= 0", "check constraint", "format_version"),
            new("", "", "check constraint", "format_version")
            {
                Statement = $"ALTER TABLE {ReceiptTable} NOCHECK CONSTRAINT ALL",
            },
            new("", "", "check constraint", "format_version")
            {
                Statement =
                    $"ALTER TABLE {ReceiptTable} NOCHECK CONSTRAINT ALL; ALTER TABLE {ReceiptTable} CHECK CONSTRAINT ALL",
            },
            new("PRIMARY KEY", "UNIQUE", "primary key", "scope_key", "operation_id"),
            new(
                "PRIMARY KEY",
                "PRIMARY KEY NONCLUSTERED",
                "primary key",
                "scope_key",
                "operation_id"
            ),
            new(
                "(scope_key, operation, operation_id)",
                "(operation_id, operation, scope_key)",
                "primary key",
                "scope_key"
            ),
            new(
                "operation_id)",
                "operation_id) WITH (IGNORE_DUP_KEY = ON)",
                "primary key",
                "scope_key"
            ),
        ];

    public override string UnreadableReceiptSql =>
        $"UPDATE {ReceiptTable} SET result = result + NCHAR(0)";

    public override Task VerifyTableAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    ) => Store.VerifyTableAsync(connection, cancellationToken);

    public override void Register<TStore>(
        IServiceCollection services,
        string table,
        int maxTextBytes = CommandReceiptStore.DefaultMaxTextBytes
    ) => services.AddSqlServerCommandReceipts<TStore>("receipt]proof", table, maxTextBytes);

    public override async Task WaitForLockWaiterAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(deadline.Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()";
        while ((int)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }
}
