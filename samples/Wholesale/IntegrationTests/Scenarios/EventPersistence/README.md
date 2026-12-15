# Inventory event persistence scenarios

These helpers set up Inventory stock positions for the
[Wholesale integration tests](../../README.md). Inventory stores stock as event streams with
inline current state. See
[Gloaming.EventSourcing](../../../../../src/Gloaming.EventSourcing/README.md) and
[Gloaming.Messaging](../../../../../src/Gloaming.Messaging/README.md) for the mechanisms.

## Composition and fixtures

[`DemoComposition`](DemoComposition.cs) registers a scoped `DemoClock` as the `TimeProvider`, a
scoped tenant accessor, `AddInventoryDatabase`, `AddStockPositionHistory`,
`AddStockPositionCommands` and `AddStockPositionQueries`. [`DemoClock`](DemoClock.cs)'s
`WithClock` extension sets the scope's time.

[`FixtureHistories`](FixtureHistories.cs) builds a three-event history from the
[Inventory literals](../../Fixtures/Inventory/README.md) with a fixed stream ID and timestamps.
An optional multiplier scales the receipt quantities.

## Journeys

- [`DemoJourneys`](DemoJourneys.cs) imports the fixture history for `wholesale-alpha` and
  `wholesale-beta` under one stream ID, with Beta quantities doubled. It reads current,
  version 2, as-of and before-open state.
- [`AppendJourneys`](AppendJourneys.cs) opens a position, commits receipts of 10.125 and 2.875
  in one command, and reads history and inline state.
- [`StockIssueJourney`](StockIssueJourney.cs) receives 7 and 6, issues 4 and 3, and checks the
  availability filter. Inventory rejects a further issue of 7 as insufficient stock.
- [`RebuildJourney`](RebuildJourney.cs) rebuilds one position's inline state in a caller
  transaction, then receives 1 more.
- [`SchemaEvolutionJourney`](SchemaEvolutionJourney.cs) imports the v1 history, appends a
  current receipt of 2 and rebuilds. It fails if the stored event rows change.
- [`OutboxJourney`](OutboxJourney.cs) handles an admitted stock-issue command and dispatches its
  reply to RabbitMQ through [`InventoryRabbitMqPublisher`](InventoryRabbitMqPublisher.cs).
- [`InboxJourney`](InboxJourney.cs) publishes a stock-issue command to RabbitMQ, receives it and
  processes the inbox.

`TestEntryPoint` runs two journey sets as child processes. `--scenario history` runs
`DemoJourneys`, `AppendJourneys`, `StockIssueJourney` and `RebuildJourney`;
[`HistoryReadTests`](../../EventPersistence/HistoryReadTests.cs) asserts their six output
lines. `--scenario schema-evolution` runs `SchemaEvolutionJourney`;
[`AppendTests.Upcasting`](../../EventPersistence/AppendTests.Upcasting.cs) runs it twice
against one database.

## Durable stock-issue command intake

[`InventoryRabbitMqReceiver`](InventoryRabbitMqReceiver.cs) parses a delivery and validates it
through Inventory's `StockIssueMessageAdmission` against the admitted Organizations. It
commits the inbox row, then acknowledges the delivery.
[`InboxDispatchTests`](../../EventPersistence/InboxDispatchTests.cs) runs
`InboxJourney` and covers intake, processing, refusal and recovery.

## Tests that use these helpers

- [`AppendTests`](../../EventPersistence/AppendTests.cs) and its partial classes use
  `DemoComposition` and the fixture timestamps. `AppendTests.Rebuilding` runs `RebuildJourney`.
- [`HistoryReadTests`](../../EventPersistence/HistoryReadTests.cs) uses `FixtureHistories`.
- [`OutboxDispatchTests`](../../EventPersistence/OutboxDispatchTests.cs) runs `OutboxJourney`
  and uses the RabbitMQ publisher.
