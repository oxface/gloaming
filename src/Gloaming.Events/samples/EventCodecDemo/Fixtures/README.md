# Event codec literal fixtures

The envelopes contain only event name, schema version and payload. Stream identity and version,
timestamps, attribution and storage are outside the codec envelope.

The [receipt example](../README.md) reads `Receipt/received.v1.json` and `Receipt/received.v2.json`.
Both record quantity 10.125; v1 uses `quantity` and v2 uses `receivedQuantity`.

Purchasing `line-set.v1.json` is a literal fixture matching the archived
[line event contract](https://github.com/oxface/gloaming/blob/15d1ec6ce85f872e4547b37c33658dea76b25d03/modules/Purchasing/Purchasing/PurchaseOrders/Events/PurchaseOrderEvents.cs).
Its values deliberately give quantity 2.5 and unit price 12.5. Purchasing v2 renames flat
fields; v3 nests the same line facts. The [codec benchmarks](../../../benchmarks/EventCodec.PerformanceTests/README.md)
decode the Purchasing line literals.
