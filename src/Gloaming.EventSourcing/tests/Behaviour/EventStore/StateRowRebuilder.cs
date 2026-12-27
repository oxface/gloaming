using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The rebuilder for the rows of StateRowStore.
public sealed class StateRowRebuilder<TRow>(
    DbContext database,
    AggregateStateMapping<Ledger, TRow> mapping
)
    : AggregateRebuilder<Ledger, Movement, LedgerStream, TRow>(
        database,
        "ledger",
        mapping,
        new Reader(database)
    )
    where TRow : class, IInlineStateRecord
{
    protected override Ledger Rehydrate(LedgerStream observedStream, IReadOnlyList<Movement> events)
    {
        ArgumentNullException.ThrowIfNull(observedStream);

        return new(observedStream.Id, observedStream.Version, Ledger.Fold(events));
    }

    private sealed class Reader(DbContext database)
        : EventHistoryReader<Movement, LedgerStream, StoredEventRecord>(database, "ledger")
    {
        protected override Movement DecodeEvent(StoredEventRecord record) =>
            record.Payload.Deserialize<Movement>()!;
    }
}
