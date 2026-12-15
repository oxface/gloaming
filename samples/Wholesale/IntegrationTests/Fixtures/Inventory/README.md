# Wholesale Inventory event fixtures

These literal envelopes hold an event name, schema version and payload. The test project
copies them to its output directory.
[`FixtureHistories`](../../Scenarios/EventPersistence/FixtureHistories.cs) supplies stream
identity, order and timestamps.

- `opened.v1.json` records an opened stock position.
- `received.v1.json` records a receipt of 10.125.
- `received-second.v1.json` records a receipt of 2.875 with a delivery reference.
- `received.v2.json` records a receipt of 10.125 with the `receivedQuantity` field instead of
  `quantity`.

`FixtureHistories` builds a three-event history from the v1 files. The upcasting tests read the
v2 file. These payloads belong to Wholesale Inventory, not to the reusable codec.
