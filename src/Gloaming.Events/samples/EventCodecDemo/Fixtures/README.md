# Event codec literal fixtures

Inventory `opened.v1.json` and `received.v1.json` are byte-for-byte copies of the frozen
[`StockPositionEvents` fixtures](https://github.com/oxface/gloaming/tree/15d1ec6ce85f872e4547b37c33658dea76b25d03/tests/ApplicationTests/Fixtures/StockPositionEvents)
at original checkpoint `15d1ec6`. Their durable aliases, identifiers, field names and decimal
quantity are retained. The active build/runtime uses only these local copies.

Purchasing `line-set.v1.json` is a literal fixture matching the archived
[line event contract](https://github.com/oxface/gloaming/blob/15d1ec6ce85f872e4547b37c33658dea76b25d03/modules/Purchasing/Purchasing/PurchaseOrders/Events/PurchaseOrderEvents.cs).
Its values deliberately give quantity 2.5 and unit price 12.5.

The envelopes contain only event name, schema version and payload. Stream identity/version,
timestamps, attribution and storage are outside the codec envelope.

Inventory `received-second.v1.json` uses the existing v1 schema; the receipt adds 2.875 and a
delivery reference. Wholesale's event-persistence scenarios replay the Inventory literals.

The upcasting slice adds independently authored `Inventory/received.v2.json` and
`Purchasing/line-set.v2.json` / `line-set.v3.json`. The Inventory quantity is unchanged at
10.125 but the field is `receivedQuantity`. Purchasing v2 renames flat fields; v3 nests the
same line facts. The [codec benchmarks](../../../benchmarks/EventCodec.PerformanceTests/README.md)
decode the Purchasing line literals. Every earlier v1 JSON file remains byte-for-byte unchanged.
