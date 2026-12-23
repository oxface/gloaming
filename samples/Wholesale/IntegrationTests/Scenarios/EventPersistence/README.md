# Inventory event persistence scenarios

These helpers set up Inventory stock positions for the
[Wholesale integration tests](../../README.md). Inventory stores stock as event streams with
inline current state. See
[Gloaming.EventSourcing](../../../../../src/Gloaming.EventSourcing/README.md) and
[Gloaming.Messaging](../../../../../src/Gloaming.Messaging/README.md) for the mechanisms.

## Composition and fixtures

[`DemoComposition`](DemoComposition.cs) registers a scoped `DemoClock` as the `TimeProvider`, a
scoped tenant and actor context (`AddTenantContext`, `AddActorContext`), `AddInventoryDatabase`,
the stock position history reader, `AddStockPositionCommands` and `AddStockPositionQueries`.
[`DemoClock`](DemoClock.cs)'s `WithClock` extension sets the scope's time.

[`FixtureHistories`](FixtureHistories.cs) builds a three-event history from the
[Inventory literals](../../Fixtures/Inventory/README.md) with a fixed stream ID and timestamps.
An optional multiplier scales the receipt quantities.
[`InventoryHistorySeed`](InventoryHistorySeed.cs) stages such a history with its inline state.

## Journeys

- [`RebuildJourney`](RebuildJourney.cs) rebuilds one position's inline state in a caller
  transaction, then receives 1 more.
- [`OutboxJourney`](OutboxJourney.cs) handles an admitted reservation command and dispatches its
  reply to RabbitMQ through [`InventoryRabbitMqPublisher`](InventoryRabbitMqPublisher.cs).

Each journey runs in the test process.

## Tests that use these helpers

- [`AppendTests`](../../EventPersistence/AppendTests.cs) and its partial classes use
  `DemoComposition` and the fixture timestamps. `AppendTests.Rebuilding` runs `RebuildJourney`.
- [`HistoryReadTests`](../../EventPersistence/HistoryReadTests.cs) uses `FixtureHistories`.
- [`OutboxDispatchTests`](../../EventPersistence/OutboxDispatchTests.cs) runs `OutboxJourney`
  and uses the RabbitMQ publisher.
