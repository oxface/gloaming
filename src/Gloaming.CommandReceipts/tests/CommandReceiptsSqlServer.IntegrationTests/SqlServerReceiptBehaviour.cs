using System.Data.Common;
using Gloaming.CommandReceipts.TestSupport;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

[assembly: AssemblyFixture(
    typeof(Gloaming.CommandReceipts.SqlServer.IntegrationTests.SqlServerFixture)
)]

namespace Gloaming.CommandReceipts.SqlServer.IntegrationTests;

// One container for the suite; each test creates its own database in it.
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer container = new MsSqlBuilder(
        "mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff"
    ).Build();

    public async ValueTask InitializeAsync() => await container.StartAsync();

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    public async Task<string> CreateDatabaseAsync(
        bool readCommittedSnapshot,
        CancellationToken cancellationToken
    )
    {
        // Only a locally generated identifier is interpolated.
        string database = "proof_" + Guid.NewGuid().ToString("N");
        await using var connection = new SqlConnection(container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{database}]";
        await command.ExecuteNonQueryAsync(cancellationToken);
        if (readCommittedSnapshot)
        {
            command.CommandText = $"ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new SqlConnectionStringBuilder(container.GetConnectionString())
        {
            InitialCatalog = database,
        }.ConnectionString;
    }
}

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

    public override Task<CommandReceiptContent?> AcquireAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CancellationToken cancellationToken
    ) => Store.AcquireAsync(transaction, key, input, cancellationToken);

    public override Task RetainAsync(
        DbTransaction transaction,
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result,
        CancellationToken cancellationToken
    ) => Store.RetainAsync(transaction, key, input, result, cancellationToken);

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
