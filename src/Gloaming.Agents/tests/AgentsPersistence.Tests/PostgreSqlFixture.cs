using Npgsql;
using Testcontainers.PostgreSql;

namespace Gloaming.Agents.Persistence.Tests;

public sealed class PostgreSqlFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:18.6").Build();

    public async ValueTask InitializeAsync() => await postgres.StartAsync();

    public ValueTask DisposeAsync() => postgres.DisposeAsync();

    public async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken)
    {
        var options = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            Pooling = false,
        };
        await using var connection = new NpgsqlConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        // Only a locally generated identifier goes into the DDL.
        options.Database = "proof_" + Guid.NewGuid().ToString("N");
        await using var create = new NpgsqlCommand(
            $"CREATE DATABASE \"{options.Database}\"",
            connection
        );
        await create.ExecuteNonQueryAsync(cancellationToken);
        return options.ConnectionString;
    }
}
