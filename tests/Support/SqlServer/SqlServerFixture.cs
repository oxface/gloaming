using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Gloaming.Tests.Infrastructure;

// One SQL Server container per suite; each proof creates its own database in it.
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _sqlServer = new MsSqlBuilder(
        "mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff"
    ).Build();

    // Each CREATE DATABASE locks the server's model database, and one that waits too long for that
    // lock fails with error 1807. A fixture owns its server, so its own gate covers that server.
    // Two, not more: on four processors six suites create at most four at once and Messaging two,
    // so a gate of four or more holds nothing back. With two, one creation can still wait for the
    // other's lock.
    private readonly SemaphoreSlim _createDatabaseGate = new(2, 2);

    public async ValueTask InitializeAsync() => await _sqlServer.StartAsync();

    public async ValueTask DisposeAsync() => await _sqlServer.DisposeAsync();

    // A database with READ_COMMITTED_SNAPSHOT on, the default on Azure SQL Database: a read
    // outside a writer's transaction sees the last committed rows instead of waiting for it, as
    // on PostgreSQL. With it off, SQL Server's default for a new database, such a read waits.
    public Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        CreateDatabaseAsync(readCommittedSnapshot: true, cancellationToken);

    public Task<string> CreateDatabaseAsync(
        bool readCommittedSnapshot,
        CancellationToken cancellationToken
    ) => CreateDatabaseAsync("", readCommittedSnapshot, cancellationToken);

    // With clauses for CREATE DATABASE, such as a collation. A contained database needs a server
    // setting, which stays on.
    public async Task<string> CreateDatabaseAsync(
        string options,
        CancellationToken cancellationToken
    )
    {
        await using (var connection = new SqlConnection(_sqlServer.GetConnectionString()))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText =
                "EXEC sp_configure 'contained database authentication', 1; RECONFIGURE";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return await CreateDatabaseAsync(options, true, cancellationToken);
    }

    private async Task<string> CreateDatabaseAsync(
        string options,
        bool readCommittedSnapshot,
        CancellationToken cancellationToken
    )
    {
        // Only a locally generated identifier and the test's own clauses are interpolated; no consumer
        // input or credentials.
        string database = "proof_" + Guid.NewGuid().ToString("N");
        await using var connection = new SqlConnection(_sqlServer.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Test setup: about four times the slowest statement measured on a loaded machine (29 s).
        command.CommandTimeout = 120;
        command.CommandText = $"CREATE DATABASE [{database}] {options}";
        await _createDatabaseGate.WaitAsync(cancellationToken);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _createDatabaseGate.Release();
        }

        // A new database has the setting off, so only "on" is sent.
        if (readCommittedSnapshot)
        {
            command.CommandText = $"ALTER DATABASE [{database}] SET READ_COMMITTED_SNAPSHOT ON";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new SqlConnectionStringBuilder(_sqlServer.GetConnectionString())
        {
            InitialCatalog = database,
            // Each proof gets a new database. Retaining its idle pool holds server sessions.
            Pooling = false,
        }.ConnectionString;
    }
}
