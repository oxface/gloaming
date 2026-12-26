using Gloaming.Samples.Wholesale.Api;
using Gloaming.Tests.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Tests.Api;

public sealed partial class RowSecurityTests
{
    // Row security proofs keep one pooled Sales backend, so consecutive requests reuse it.
    private async Task<RowSecurityHost> StartRowSecurityAsync(
        Action<IEndpointRouteBuilder>? endpoints = null,
        bool prepareMemberships = false
    )
    {
        var logins = await ApiHostLogins.CreateAsync(postgres, pooledSales: true);
        var proof = new RowSecurityHost(logins);
        try
        {
            proof.App = await ApiHost.StartAsync(postgres, logins: logins, configureApp: endpoints);
            if (prepareMemberships)
                await MembershipTests.PrepareMembershipsAsync(proof.App);

            return proof;
        }
        catch
        {
            await proof.DisposeAsync();
            throw;
        }
    }

    private sealed class RowSecurityHost(ApiHostLogins logins) : IAsyncDisposable
    {
        internal ApiHost App { get; set; } = null!;
        internal string SalesConnection => logins.Sales;
        internal string AccessConnection => logins.Access;
        internal string InventoryConnection => logins.Inventory;
        internal string OwnerConnection => logins.Owner;
        internal string SalesRole => new NpgsqlConnectionStringBuilder(logins.Sales).Username!;
        internal string AccessRole => new NpgsqlConnectionStringBuilder(logins.Access).Username!;
        internal string InventoryRole =>
            new NpgsqlConnectionStringBuilder(logins.Inventory).Username!;

        // The check that every start of the Api runs on its three logins.
        internal Task VerifyLoginsAsync() =>
            ApiLogins.VerifyAsync(logins.Access, logins.Sales, logins.Inventory, Token);

        // Another start of the Api on the database and logins of this one.
        internal Task<ApiHost> RestartAsync(PostgreSqlFixture postgres) =>
            ApiHost.StartAsync(postgres, logins: logins, initialize: false, provision: false);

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
                DROP ROLE IF EXISTS {identifiers.QuoteIdentifier(InventoryRole)};
                """,
                connection
            );
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
