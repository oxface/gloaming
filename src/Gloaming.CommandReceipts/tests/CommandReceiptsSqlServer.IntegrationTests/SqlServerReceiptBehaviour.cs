using System.Data.Common;
using Gloaming.CommandReceipts.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.Data.SqlClient;

[assembly: AssemblyFixture(typeof(SqlServerFixture))]

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// READ_COMMITTED_SNAPSHOT off, SQL Server's default for a new database.
public sealed class SqlServerReceiptBehaviour(SqlServerFixture sqlServer)
    : ReceiptBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: false));

// READ_COMMITTED_SNAPSHOT on: ReadCommitted reads use row versions instead of shared locks.
public sealed class SqlServerSnapshotReceiptBehaviour(SqlServerFixture sqlServer)
    : ReceiptBehaviour(new SqlServerHarness(sqlServer, readCommittedSnapshot: true));

// The schema name contains a closing bracket, so the store's quoting is exercised.
internal sealed class SqlServerHarness(SqlServerFixture sqlServer, bool readCommittedSnapshot)
    : ReceiptHarness
{
    internal static readonly SqlServerCommandReceipts Store = new("receipt]proof", "results");

    private string connectionString = "";

    public override string ReceiptTable => "[receipt]]proof].[results]";

    public string ConnectionString => connectionString;

    public override async Task CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        connectionString = await sqlServer.CreateDatabaseAsync(
            readCommittedSnapshot,
            cancellationToken
        );
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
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
        var connection = new SqlConnection(connectionString);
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

    public override async Task WaitForLockWaiterAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(deadline.Token);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT count(*) FROM sys.dm_tran_locks WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()";
        while ((int)(await command.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(25, deadline.Token);
    }
}
