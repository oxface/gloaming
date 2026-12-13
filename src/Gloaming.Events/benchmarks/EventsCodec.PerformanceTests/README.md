# Event codec benchmarks

Use the pinned .NET SDK to measure decoding a current event and the one-step
and two-step upcast paths to the same current event. The benchmarks decode the
literal Purchasing envelopes with consumer upcasters, both in [Fixtures](Fixtures).
`line-set.v1.json` matches the archived
[line event contract](https://github.com/oxface/gloaming/blob/15d1ec6ce85f872e4547b37c33658dea76b25d03/modules/Purchasing/Purchasing/PurchaseOrders/Events/PurchaseOrderEvents.cs).
Its values deliberately give quantity 2.5 and unit price 12.5. v2 renames flat fields; v3
nests the same line facts. The suite references the
[codec sample](../../samples/EventCodecDemo/README.md) for its envelope reader.
BenchmarkDotNet measures codec calls against pre-parsed envelopes, with
file reads, envelope parsing and codec setup outside measurement.

Run the selected target from the repository root.

```sh
npm run perf:events
```

BenchmarkDotNet writes native HTML, JSON, CSV and Markdown under
`.artifacts/performance/event-codec/results/`; a new run replaces earlier reports. Compare time and bytes allocated per
decode on the same host and runtime. For BenchmarkDotNet-specific arguments,
invoke the console project directly with `dotnet run -c Release -- --help`
from its project folder.
