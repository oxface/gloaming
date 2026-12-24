# Event-sourced aggregates

Event sourcing stores an aggregate as its events, with its current state beside them. It is a choice
for one aggregate; ordinary EF state is [the default](modules.md), and publishing
[events](events.md) to other modules does not need it.

The rules below take one line each. The linked library section gives the reason and the exact API.

## Decide before the first event

- **Personal data:** decide how to erase it, because events are never changed or deleted
  ([personal data in events](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#personal-data-in-events)).
- **A definition number:** keep it inside the inline state from the first version, and raise it when
  the state's meaning or `Evolve` changes
  ([changing the inline state](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#changing-the-inline-state-or-evolve)).

```csharp
internal sealed record StockItemBody(int Definition, StockItemState State);

internal sealed class StockItemStateMapping : AggregateStateMapping<StockItem, StockItemRow>
{
    // Raise it with every change to what the state means or to how Evolve computes it.
    private const int Definition = 1;

    public override StockItem ToAggregate(StockItemRow row) =>
        new(row.StreamId, row.Version, Read(row));

    public override StockItemRow ToRow(StockItem aggregate) =>
        new()
        {
            Body = JsonSerializer.SerializeToElement(
                new StockItemBody(Definition, aggregate.State!)),
        };

    // Queries that read the row alone call this too.
    internal static StockItemState Read(StockItemRow row)
    {
        var body = row.Body.Deserialize<StockItemBody>()!;
        return body.Definition == Definition
            ? body.State
            : throw new InvalidDataException("Regenerate this stock item's inline state.");
    }
}
```

## Set up the aggregate and its store

Select Gloaming's EventSourcing core and native EF store, then read their exact current contracts.
Use consumer-owned immutable state/facts and pure evolution. Stable event names/schema versions
and JSON encoding belong to the module; persisted CLR names are not the event contract.

Configure the complete stream key, event/header mappings and one required inline aggregate
state. Appends stage the accepted events, head and inline state together for an ordinary EF
save; the store needs no save-coordinator registration, and nothing stops the module's own code
from editing those rows directly. The store does not save or commit; the module's operation
[owns the transaction](modules.md#common-module-steps).

For the initial example, use the named aggregate's smallest create/load lifecycle with an
explicit creation fact. Add business decisions only from actual requirements.

## Load, decide and append

- **The aggregate owns decisions and evolution.** Its methods check the business rules; loading asks
  none, because a fact that was accepted once must still load
  ([aggregate contract](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md)).
- **A decision that depends on a stream you only read** must also update that stream's header, on
  condition of the version you read, because an append checks only the streams it writes. When no
  row changes, decide again
  ([deciding from a stream you only read](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#deciding-from-a-stream-you-only-read)).
- **Several streams in one transaction:** append them all, then save once
  ([several streams](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#several-streams-in-one-transaction)).
- **Do not hide a stream from its store,** for example with a query filter on archived streams. It
  loads as missing, and creating it then fails on every attempt
  ([hidden streams](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#do-not-hide-a-stream-from-its-store)).

## Read and rebuild

To show current state, read the state row alone, not the stream's header first. Such a query must
check the definition number itself
([reading current state](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#reading-current-state)).

Ordinary aggregate loading uses validated inline state at the current head.
Explicit history reading and complete regeneration are separate operations; production reads
do not silently rebuild or emit historical side effects. Payload upcasting is independently
selected. After you raise the definition number, a stream is refused until it is
[regenerated](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#complete-regeneration-operations).

Done: native tests prove contiguous facts, consistent event/head/inline-state versions,
optimistic conflicts, complete rollback and replay of retained literal data when compatibility
is promised.
