using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.EventStoreBehaviour;

// The ledger over a state row, a context and a state mapping that the proof chooses.
public sealed class StateRowStore<TRow>(
    DbContext database,
    AggregateStateMapping<Ledger, TRow> mapping
)
    : InlineStateEventStore<Ledger, Movement, LedgerStream, StoredEventRecord, TRow>(
        database,
        new StateRowRecords(),
        mapping,
        TimeProvider.System
    )
    where TRow : class, IInlineStateRecord
{
    protected override LedgerStream CreateStream(Guid id) => new();
}
