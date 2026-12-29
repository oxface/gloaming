using Gloaming.Events.Serialization;
using Gloaming.Samples.Wholesale.Inventory;
using Gloaming.Samples.Wholesale.Inventory.StockPositions;

namespace Gloaming.Samples.Wholesale.Tests.Scenarios.EventPersistence;

// Finite demonstration setup only. The caller establishes tenancy and saves/commits.
// This is not an expected-version append implementation.
internal static class InventoryHistorySeed
{
    internal static void Add(
        InventoryDbContext database,
        Guid id,
        IReadOnlyList<(SerializedEvent Event, DateTimeOffset RecordedAt)> history
    )
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentOutOfRangeException.ThrowIfLessThan(history.Count, 1);

        string owner = database.RequiredOrganizationKey;
        var codec = StockPositionCodec.CreateCodec();
        IStockPositionEvent[] facts = history
            .Select(item =>
                codec.Deserialize(
                    item.Event.EventName,
                    item.Event.SchemaVersion,
                    item.Event.Payload
                )
            )
            .ToArray();
        var state = StockPositionAggregate.FromHistory(id, history.Count, facts).State!;
        var main = StockPositionStateRow.FromState(
            owner,
            id,
            history.Count,
            history[^1].RecordedAt,
            state
        );
        database.Add(
            new EventStream
            {
                OrganizationKey = owner,
                Id = id,
                StreamType = StockPositionHistoryReader.StreamType,
                Version = history.Count,
                CreatedAt = history[0].RecordedAt,
                UpdatedAt = history[^1].RecordedAt,
            }
        );
        long version = 0;
        foreach (var (envelope, recordedAt) in history)
            database.Add(
                new StoredEvent
                {
                    OrganizationKey = owner,
                    EventId = Guid.NewGuid(),
                    StreamId = id,
                    StreamVersion = ++version,
                    EventName = envelope.EventName,
                    SchemaVersion = envelope.SchemaVersion,
                    Payload = envelope.Payload.Clone(),
                    RecordedAt = recordedAt,
                }
            );
        database.Add(main);
    }
}
