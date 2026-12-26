# Events family

Two independent tools for stored events, usable without the event store.

| Package | Use it for |
| --- | --- |
| [Gloaming.Events.Serialization](Gloaming.Events.Serialization/README.md) | Events as JSON under names and schema versions that you register, and reading old versions through upcasters. |
| [Gloaming.Events.History](Gloaming.Events.History/README.md) | Checking that a range of stored events has no gap, no duplicate and no time that goes back. |

The Wholesale sample uses both for its
[stock positions](../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionCodec.cs). The
[test guide](../../tests/README.md#maintained-suites) lists the suites.
