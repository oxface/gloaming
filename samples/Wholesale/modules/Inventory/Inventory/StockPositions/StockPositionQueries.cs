using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed class StockPositionQueries(InventoryDbContext database) : IStockPositionQueries
{
    public async Task<StockPositionHistory?> ReadCurrentAsync(
        Guid id,
        CancellationToken cancellationToken
    )
    {
        database.RequireOrganization();

        // The row carries its own version and time. Reading the stream header first would let an
        // append commit between the two reads.
        var current = await database
            .StockPositions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.StreamId == id, cancellationToken);
        return current?.ReadState().ToHistory(id, current.Version, current.RecordedAt);
    }
}
