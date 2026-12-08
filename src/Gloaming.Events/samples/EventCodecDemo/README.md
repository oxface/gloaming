# Literal receipt codec and upcasting example

One BCL-only consumer of Events.Serialization reads independently authored v1 and v2 receipt
JSON through an explicit registry, upgrades the old field name and writes schema 2. There is
no history, database, DI, host, context-library or Wholesale dependency in the executable.

```bash
dotnet run --project src/Gloaming.Events/samples/EventCodecDemo/EventCodecDemo.csproj
```

Expected output: `receipt: v1=10.125, v2=10.125, write-schema=2`.

[CodecExample](CodecExample.cs) supplies its DTO, native JSON options and `quantity` →
`receivedQuantity` step. The alias stays `inventory.stock-position.received`; the v1/v2
[literal files](Fixtures/Inventory) remain unchanged. The consumer parses its envelopes
before decoding. Upcasting applies on reads; serialization writes the declared current shape,
without changing the original stored envelope.

The literal paths/provenance remain in [Fixtures](Fixtures/README.md), including payloads
linked into Wholesale tests. The library's [codec](../../tests/EventSerialization.Tests/CodecTests.cs),
[upcasting](../../tests/EventSerialization.Tests/UpcastingTests.cs) and
[history](../../tests/EventHistory.Tests/HistoryTests.cs) suites own the unknown/invalid schema,
renamed-field, chained-upcast and range-integrity proofs. For native JSON behavior and
extension limits, read the [serialization contract](../../Gloaming.Events.Serialization/README.md).
History remains an independently selected [library](../../Gloaming.Events.History/README.md).
