# Event codec literal fixtures

The envelopes contain only event name, schema version and payload. Stream identity and version,
timestamps, attribution and storage are outside the codec envelope.

The [receipt example](../README.md) reads `Receipt/received.v1.json` and `Receipt/received.v2.json`.
Both record quantity 10.125; v1 uses `quantity` and v2 uses `receivedQuantity`.
The [codec benchmarks](../../../benchmarks/EventsCodec.PerformanceTests/README.md) own the
Purchasing line literals and read them with this sample's envelope reader.
