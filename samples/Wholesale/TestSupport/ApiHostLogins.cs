using Gloaming.Tests.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.TestSupport;

// The table owner sets up and inspects each disposable database; the host itself runs only on
// the three restricted logins that ApiLogins creates, as the product setup does.
internal sealed record ApiHostLogins(string Owner, string Access, string Sales, string Inventory)
{
    internal static async Task<ApiHostLogins> CreateAsync(
        PostgreSqlFixture postgres,
        string? owner = null,
        bool pooledSales = false
    )
    {
        owner ??= await postgres.CreateDatabaseAsync(TestContext.Current.CancellationToken);
        // Each host owns a disposable database; retaining a pool per database exhausts the shared test server.
        var settings = new NpgsqlConnectionStringBuilder(owner) { Pooling = false };
        string suffix = Guid.NewGuid().ToString("N");
        string password = Guid.NewGuid().ToString("N");
        return new(
            settings.ConnectionString,
            new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            {
                Username = "http_access_" + suffix,
                Password = password,
            }.ConnectionString,
            new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            {
                Username = "http_sales_" + suffix,
                Password = password,
                Pooling = pooledSales,
                MaxPoolSize = 1,
            }.ConnectionString,
            new NpgsqlConnectionStringBuilder(settings.ConnectionString)
            {
                Username = "http_inventory_" + suffix,
                Password = password,
            }.ConnectionString
        );
    }
}
