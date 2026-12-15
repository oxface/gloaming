using Microsoft.AspNetCore.Builder;
using Npgsql;

namespace Gloaming.Samples.Wholesale.IntegrationTests.Api;

public sealed partial class CompositionTests
{
    // Row security proofs keep one pooled Sales backend, so consecutive requests reuse it.
    private async Task<RowSecurityHost> StartRowSecurityAsync(
        Action<WebApplication>? endpoints = null,
        bool prepareMemberships = false
    )
    {
        var logins = await NewLoginsAsync(pooledSales: true);
        var proof = new RowSecurityHost(logins);
        try
        {
            proof.App = await StartAsync(logins: logins, afterContext: endpoints);
            if (prepareMemberships)
                await PrepareMembershipsAsync(proof.App);

            return proof;
        }
        catch
        {
            await proof.DisposeAsync();
            throw;
        }
    }

    private sealed class RowSecurityHost(TestLogins logins) : IAsyncDisposable
    {
        internal WebApplication App { get; set; } = null!;
        internal string SalesConnection => logins.Sales;
        internal string AccessConnection => logins.Access;
        internal string OwnerConnection => logins.Owner;
        internal string SalesRole => new NpgsqlConnectionStringBuilder(logins.Sales).Username!;
        internal string AccessRole => new NpgsqlConnectionStringBuilder(logins.Access).Username!;

        internal async Task SqlAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(logins.Owner);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Token);
        }

        internal async Task<T> ScalarAsync<T>(string sql)
        {
            await using var connection = new NpgsqlConnection(logins.Owner);
            await connection.OpenAsync(Token);
            await using var command = new NpgsqlCommand(sql, connection);
            return (T)(await command.ExecuteScalarAsync(Token))!;
        }

        public async ValueTask DisposeAsync()
        {
            if (App is not null)
                await App.DisposeAsync();

            using var pool = new NpgsqlConnection(logins.Sales);
            NpgsqlConnection.ClearPool(pool);
            var settings = new NpgsqlConnectionStringBuilder(logins.Owner);
            string database = settings.Database!;
            settings.Database = "postgres";
            using var identifiers = new NpgsqlCommandBuilder();
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync(CancellationToken.None);
            await using var drop = new NpgsqlCommand(
                $"""
                DROP DATABASE {identifiers.QuoteIdentifier(database)} WITH (FORCE);
                DROP ROLE IF EXISTS {identifiers.QuoteIdentifier(SalesRole)};
                DROP ROLE IF EXISTS {identifiers.QuoteIdentifier(AccessRole)};
                """,
                connection
            );
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
