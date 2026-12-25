using Gloaming.Samples.Wholesale.Sales;
using Gloaming.StorageVerification;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Api;

// Every HTTP startup compares the Gloaming table that this host registers, the Sales command
// receipts, with the DDL text of its Gloaming version, and stops when it differs. The host registers
// no Messaging table: the worker runs those and verifies them.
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
