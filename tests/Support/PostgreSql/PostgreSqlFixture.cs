using Npgsql;
using Testcontainers.PostgreSql;

namespace Gloaming.Tests.Infrastructure;

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(
        "postgres:18.6@sha256:e3d24f6906d0760bf4da0dae872415391ededefad23fd471c47dc53b0ddf3c42"
    )
        // The image's volume, which holds PGDATA. In memory, removing the container deletes no files.
        .WithTmpfsMount("/var/lib/postgresql")
        .Build();

    public async ValueTask InitializeAsync() => await _postgres.StartAsync();

    public async ValueTask DisposeAsync() => await _postgres.DisposeAsync();

    public async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        // Only a locally generated identifier is interpolated; no consumer input or credentials.
        string database = "proof_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
        {
            Database = database,
            // Each proof gets a new database. Retaining its idle pool exhausts the shared container.
            Pooling = false,
        }.ConnectionString;
    }
}
