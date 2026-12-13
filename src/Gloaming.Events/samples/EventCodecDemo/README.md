# Literal receipt codec and upcasting example

One BCL-only consumer of Events.Serialization reads independently authored v1 and v2 receipt
JSON through an explicit registry, upgrades the old field name and writes schema 2. There is
no history, database, DI, host, context-library or Wholesale dependency in the executable.

```bash
dotnet run --project src/Gloaming.Events/samples/EventCodecDemo/EventCodecDemo.csproj
```

Expected output: `receipt: v1=10.125, v2=10.125, write-schema=2`.

[CodecExample](CodecExample.cs) supplies its DTO, native JSON options and `quantity` →
`receivedQuantity` step. Both [literal files](Fixtures/Receipt) use the alias
`receiving.receipt-recorded`. The consumer parses its envelopes before decoding. Upcasting
applies on reads; serialization writes the declared current shape without changing the
original stored envelope.

See [Fixtures](Fixtures/README.md) for the literal envelope shapes. The library's
[codec](../../tests/EventsSerialization.Tests/CodecTests.cs),
[upcasting](../../tests/EventsSerialization.Tests/UpcastingTests.cs) and
[history](../../tests/EventsHistory.Tests/HistoryTests.cs) suites own the unknown/invalid schema,
renamed-field, chained-upcast and range-integrity proofs. For native JSON behavior and
extension limits, read the [serialization contract](../../Gloaming.Events.Serialization/README.md).
History remains an independently selected [library](../../Gloaming.Events.History/README.md).
