using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Sales;
using Gloaming.StorageVerification;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Worker;

// The run role of either transport compares each module's registered Gloaming tables with the DDL text
// of its Gloaming version before it starts the workers, and stops when they differ: the Messaging
// tables of both modules and the Sales command receipts. The modules have databases and logins of
// their own, so each is one call under its store key.
internal static class WorkerStorage
{
    internal static async Task VerifyAsync(
        IServiceProvider services,
        string salesConnection,
        string inventoryConnection,
        CancellationToken cancellationToken
    )
    {
        await using var sales = new NpgsqlConnection(salesConnection);
        await sales.OpenAsync(cancellationToken);
        await services.VerifyGloamingStorageAsync<SalesDbContext>(sales, cancellationToken);

        await using var inventory = new NpgsqlConnection(inventoryConnection);
        await inventory.OpenAsync(cancellationToken);
        await services.VerifyGloamingStorageAsync<InventoryDbContext>(inventory, cancellationToken);
    }
}
