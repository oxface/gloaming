using Gloaming.EventSourcing.EntityFrameworkCore;

namespace Gloaming.Samples.Wholesale.Inventory.StockPositions;

internal sealed class StockPositionStore
    : InlineStateEventStore<
        StockPositionAggregate,
        IStockPositionEvent,
        EventStream,
        StoredEvent,
        StockPositionStateRow
    >
{
    private readonly InventoryDbContext database;

    public StockPositionStore(InventoryDbContext database, TimeProvider timeProvider)
        : base(
            database,
            new StockPositionEventRecordMapping(),
            new StockPositionStateMapping(),
            timeProvider
        )
    {
        this.database = database;
    }

    protected override EventStream CreateStream(Guid id) =>
        new() { OrganizationKey = database.RequiredOrganizationKey };
}
