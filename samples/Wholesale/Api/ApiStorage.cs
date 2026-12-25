using Gloaming.Samples.Wholesale.Sales;
using Gloaming.StorageVerification;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Api;

// Every HTTP startup verifies the Gloaming storage that this host registers for Sales, on the Sales
// runtime login, and stops when it differs: the command receipts and the tenant row security. The
// host registers no Messaging table: the worker runs those and verifies them.
//
// ApiLogins verified the row security before, because only that check returns the restrictive
// policies, which Sales refuses. The one call can't leave a registration out. It reads the tables
// from the context as this host registers it, and ApiLogins from the one that also applies the
// policies.
internal static class ApiStorage
{
    internal static async Task VerifyAsync(
        IServiceProvider services,
        string salesConnection,
        CancellationToken cancellationToken
    )
    {
        await using var sales = new NpgsqlConnection(salesConnection);
        await sales.OpenAsync(cancellationToken);
        await services.VerifyGloamingStorageAsync<SalesDbContext>(sales, cancellationToken);
    }
}
