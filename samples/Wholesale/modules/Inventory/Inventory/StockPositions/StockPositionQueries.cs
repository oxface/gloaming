using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.Samples.Wholesale.Inventory.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed class StockPositionQueries(
    InventoryDbContext database,
    InlineStateReader<EventStream, StockPositionStateRow> stateReader
) : IStockPositionQueries
{
    public async Task<StockPositionHistory?> ReadCurrentAsync(
        Guid id,
        CancellationToken cancellationToken
    )
    {
        database.RequireOrganization();
        var stream = await database
            .EventStreams.AsNoTracking()
            .SingleOrDefaultAsync(
                row => row.Id == id && row.StreamType == StockPositionHistoryReader.StreamType,
                cancellationToken
            );
        if (stream is null)
            return null;
        var current = await stateReader.ReadAsync(stream, cancellationToken);
        return current.ReadState().ToHistory(id, current.Version, current.RecordedAt);
    }
}
