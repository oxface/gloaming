# Events inside and between modules

An event says that something has happened in the business. Keep two kinds apart:

| | Internal event | Public event |
| --- | --- | --- |
| Read by | Its own module | Any module that subscribes |
| Type | `internal`, in the implementation | Its own versioned type, in the publisher's Contracts |
| Reaction | In the same transaction; stored ones can also feed a [projection](projections.md) later | In the receiver's own transaction, through [outbox and inbox](messaging.md#outbox-and-inbox) |
| Change | When the module likes; stored ones must stay readable | Only as described [below](#change-a-public-event) |

An internal event never leaves its module. That includes the events of an
[event-sourced aggregate](event-sourcing.md). If another module read them, every internal change
could break it, and it would see data that was never meant for it. When others need to know, the
module writes a public event of its own.

In the Wholesale sample, the
[stock events](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/modules/Inventory/Inventory/StockPositions/IStockPositionEvent.cs)
are `internal`. What leaves Inventory has its own versioned type,
[`StockReservationDecidedV1`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/modules/Inventory/Inventory.Contracts/StockReservationDecidedV1.cs).
That type is a reply to the module that asked, not a public event that others subscribe to.

## React inside the module

Call the second step in the same operation, or raise an internal event and let
[EventReactions](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventReactions/README.md)
run the reaction before the save. Both finish in the transaction of the operation, or not at all.

## Write a public event

- **Name an event for what happened in the business, in the past tense:** `OrderPlaced`, not
  `OrderRowUpdated`.
- **Prefer one event with the resulting state** of the public part over several small changes.
  Receivers then need not know the module's steps. An event that only says "order 42 changed" makes
  every receiver call back.
- **Carry the entity's ID, its version and the time it happened.** The version lets a receiver
  [ignore an older message](messaging.md#order-and-repeats).
- **Leave the rest to the envelope:** message ID, correlation, cause and the tenant, as `TenantKey`.
- **Include personal data only when a receiver needs it.** Every receiver then keeps copies, in its
  inbox and its own tables, and erasing the data must reach them all.

```csharp
// In <Application>.Orders.Contracts
public sealed record OrderPlacedV1(
    [property: JsonRequired] Guid OrderId,
    [property: JsonRequired] long OrderVersion,
    [property: JsonRequired] DateTimeOffset PlacedAt,
    [property: JsonRequired] IReadOnlyList<OrderedItemV1> Items,
    string? CustomerReference = null); // added later: optional, so still version 1

public sealed record OrderedItemV1(
    [property: JsonRequired] Guid ItemId,
    [property: JsonRequired] decimal Quantity);

// In <Application>.Orders, on the transaction that stores the order
var placed = new OrderPlacedV1(order.Id, order.Version, order.PlacedAt,
    [.. order.Lines.Select(line => new OrderedItemV1(line.ItemId, line.Quantity))]);
await outbox.EnqueueAsync(transaction, OutgoingMessage.FromPayload(
    Guid.NewGuid(), routeKey: "orders.order-placed", messageName: "orders.order-placed",
    schemaVersion: 1, placed, Json, tenantKey), cancellationToken);
```

The version is a whole number that the aggregate raises with every change. An event-sourced
aggregate has one, its stream version. A state-stored aggregate that is published needs one of its
own: a GUID concurrency stamp has no order, and PostgreSQL's
[`xmin`](https://www.postgresql.org/docs/18/ddl-system-columns.html) is a transaction ID, not a
count of changes.

Within one solution, receivers use the publisher's type from its Contracts, and the compiler checks
both sides.

## Change a public event

Adding an optional field is compatible. `System.Text.Json` ignores a field that an older reader does
not know, unless that reader's options disallow unknown members.

Every other change is a new version: a new type with a new schema version. That includes a new
required field, a removed or renamed one, and a new meaning for an existing one. Publish it beside
the old version, as a message with an ID of its own, until the receivers have moved. A receiver that
reads both versions during the move sees two messages for the same order placement, so it checks a
business key, here the order ID, before it acts.

Mark each required field with `[JsonRequired]`. Reading a message without that field then fails.
Without the attribute, the field silently gets its default value: `OrderVersion` becomes 0.

Queued messages can be older than the code that reads them.
[Schema compatibility](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/docs/schema-compatibility.md)
lists what can still arrive in the old version.

Done: internal event types are `internal`, and each public event is a type of its own in Contracts.
A test of each receiver shows that a repeated message changes nothing and, where the receiver keeps
a copy, that an older one does not either.
