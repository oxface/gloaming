# Wholesale Inventory event fixtures

These literal envelopes contain the event name, schema version and payload. The
[Inventory event persistence proofs](../../Scenarios/EventPersistence/README.md) supply
stream identity, order, timestamps and attribution separately.

- `opened.v1.json` and `received.v1.json` match the frozen
  [`StockPositionEvents` fixtures](https://github.com/oxface/gloaming/tree/15d1ec6ce85f872e4547b37c33658dea76b25d03/tests/ApplicationTests/Fixtures/StockPositionEvents)
  byte for byte. The first receipt has quantity 10.125.
- `received-second.v1.json` adds a second receipt of 2.875 with a delivery reference.
- `received.v2.json` describes a receipt of 10.125 with the current `receivedQuantity` field
  instead of `quantity`.

Keep the literal bytes for historical replay. These payloads belong to Wholesale Inventory,
not to the reusable codec.
