# EventSourcing family

Aggregate bookkeeping, optional native EF writes, bounded event history, explicit single-stream
rebuilding and a separately selected committed event feed, on PostgreSQL or SQLite, with secondary
projection generations.

This directory groups source, documentation and library tests. Each package retains its own
public contract and dependencies; the family is not an umbrella runtime package.

| Package | Responsibility and dependencies |
| --- | --- |
| [Gloaming.EventSourcing](Gloaming.EventSourcing/README.md) | Package-free aggregate contract, optional immutable state/pending-event base, the storage-neutral IEventStore and IAggregateRebuilder contracts, and the committed feed contract: canonical envelope, cursors, limits and the EventFeed base its database packages implement. |
| [Gloaming.EventSourcing.EntityFrameworkCore](Gloaming.EventSourcing.EntityFrameworkCore/README.md) | References the core, Events.History, Gloaming.Json, Gloaming.EntityFrameworkCore, EF Core Relational and DI abstractions; EventStore implementing the core's IEventStore, bounded EventHistoryReader, independent AggregateRebuilder, optional complete AggregateRegenerator, scoped role registration, stream/envelope mapping, ordered append and one required inline aggregate state, and the ProjectionRunner that owns an EF reducer's feed turn. |
| [Gloaming.EventSourcing.Postgres](Gloaming.EventSourcing.Postgres/README.md) | Optional committed feed on PostgreSQL: trigger capture grouped by source transaction, bounded multi-stream reads, projection turns and conditional generation cutover on the caller's Npgsql transaction. References the core and Npgsql; consumer-owned source/output schemas, deployment and reducers. |
| [Gloaming.EventSourcing.Sqlite](Gloaming.EventSourcing.Sqlite/README.md) | Optional committed feed on SQLite, for single-node and test use: trigger capture with one position per row, and turns that hold the single database writer. References the core and Microsoft.Data.Sqlite. |

Each package README states its setup, errors, consumer obligations and what it does not support.
The [Wholesale Inventory tests](../../samples/Wholesale/Tests/EventPersistence/StockCommandTests.cs) demonstrate adoption.
Its separate [regeneration command](../../samples/Wholesale/Worker/Maintenance/stock-regeneration.md)
demonstrates finite consumer maintenance, native conflicts, cancellation and restart.

Library tests:

- [EventSourcing.Tests](tests/EventSourcing.Tests/EventSourcing.Tests.csproj) (aggregates and the feed contract's argument rules; no database)
- [EventSourcingPostgres.Tests](tests/EventSourcingPostgres.Tests/EventSourcingPostgres.Tests.csproj) (real PostgreSQL 18.6, standalone direct JSON consumer, the committed feed and its recovery after a writer's or a turn's session dies)
- [EventSourcingSqlite.Tests](tests/EventSourcingSqlite.Tests/EventSourcingSqlite.Tests.csproj) (the event-store suite and the committed feed on SQLite, and registration and the EF store's refusals that depend on nothing the database does) and [EventSourcingSqlServer.IntegrationTests](tests/EventSourcingSqlServer.IntegrationTests/EventSourcingSqlServer.IntegrationTests.csproj) (the same event-store behaviour suite on SQLite and SQL Server 2022)

PostgreSQL adoption proofs also live with [Wholesale](../../samples/Wholesale/Tests/Wholesale.Tests.csproj); its [integration tests](../../samples/Wholesale/IntegrationTests/EventPersistence/StockRegenerationTests.cs) cover regeneration.
The event store's [shared behaviour suite](tests/Behaviour/EventStore/EventSourcing.EventStoreBehaviour.csproj) runs on each database; its [storage tests](tests/Behaviour/EventStore/Storage) use the test-owned [CounterStorage](tests/Fixtures/CounterStorage/README.md) mapping.
The committed feed's [shared behaviour suite](tests/Behaviour/Feed/EventSourcing.FeedBehaviour.csproj) runs on PostgreSQL and SQLite over the test-owned [native feed consumers](tests/Fixtures/EventFeed/README.md).

Run a selected project from the repository root using `dotnet test --project <path>`.
The [test guide](../../tests/README.md) lists suite ownership, selection and infrastructure needs;
[development commands](../../docs/development.md) cover native/container setup.
