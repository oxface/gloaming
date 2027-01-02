# EventSourcing family

Aggregates that are stored as their events, and a feed of a module's committed events for its projections.

| Package | Use it for |
| --- | --- |
| [Gloaming.EventSourcing](Gloaming.EventSourcing/README.md) | The contracts and the aggregate base class, without a storage package, and the contract of the committed feed. |
| [Gloaming.EventSourcing.EntityFrameworkCore](Gloaming.EventSourcing.EntityFrameworkCore/README.md) | Storing events, stream headers and current state in your EF Core context; rebuilding that state; running a feed's projections through EF. |
| [Gloaming.EventSourcing.EntityFrameworkCore.SqlServer](Gloaming.EventSourcing.EntityFrameworkCore.SqlServer/README.md) | Recognizing a lost insert on SQL Server as a lost race. |
| [Gloaming.EventSourcing.Postgres](Gloaming.EventSourcing.Postgres/README.md) | The committed feed on PostgreSQL. |
| [Gloaming.EventSourcing.Sqlite](Gloaming.EventSourcing.Sqlite/README.md) | The committed feed on SQLite, for a single node and for tests. There is no feed for SQL Server. |

[Rebuild, regenerate and project](docs/maintenance.md) is the guide to operations outside an ordinary command. The
Wholesale sample
[stores its stock positions as events](../../samples/Wholesale/modules/Inventory/Inventory/StockPositions/StockPositionStore.cs).
The [test guide](../../tests/README.md#maintained-suites) lists the suites.
