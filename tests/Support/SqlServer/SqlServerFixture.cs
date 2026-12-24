using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Gloaming.Tests.Infrastructure;

// One SQL Server container per suite; each proof creates its own database in it.
public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _sqlServer = new MsSqlBuilder(
        "mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff"
    ).Build();

    public async ValueTask InitializeAsync() => await _sqlServer.StartAsync();

    public async ValueTask DisposeAsync() => await _sqlServer.DisposeAsync();

    // A database with READ_COMMITTED_SNAPSHOT on, the default on Azure SQL Database: a read
    // outside a writer's transaction sees the last committed rows instead of waiting for it, as
    // on PostgreSQL. With it off, SQL Server's default for a new database, such a read waits.
    public Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) =>
        CreateDatabaseAsync(readCommittedSnapshot: true, cancellationToken);

    public async Task<string> CreateDatabaseAsync(
        bool readCommittedSnapshot,
        CancellationToken cancellationToken
    )
    {
        // Only a locally generated identifier is interpolated; no consumer input or credentials.
        string database = "proof_" + Guid.NewGuid().ToString("N");
        await using var connection = new SqlConnection(_sqlServer.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Test setup: about four times the slowest statement measured on a loaded machine (29 s).
        command.CommandTimeout = 120;
        command.CommandText = $"CREATE DATABASE [{database}]";
        await command.ExecuteNonQueryAsync(cancellationToken);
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
