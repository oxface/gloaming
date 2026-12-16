# EventSourcing family

Aggregate bookkeeping, optional native EF writes, bounded event history, explicit single-stream
rebuilding and separately selected PostgreSQL secondary projection generations.

This directory groups source, documentation and library tests. Each package retains its own
public contract and dependencies; the family is not an umbrella runtime package.

| Package | Responsibility and dependencies |
| --- | --- |
| [Gloaming.EventSourcing](Gloaming.EventSourcing/README.md) | Package-free aggregate contract, optional immutable state/pending-event base, and the storage-neutral IEventStore and IAggregateRebuilder contracts. |
| [Gloaming.EventSourcing.EntityFrameworkCore](Gloaming.EventSourcing.EntityFrameworkCore/README.md) | References the core, Events.History, Gloaming.Json, Gloaming.EntityFrameworkCore, EF Core Relational and DI abstractions; EventStore implementing the core's IEventStore, bounded EventHistoryReader, independent AggregateRebuilder, optional complete AggregateRegenerator, scoped role registration, stream/envelope mapping, ordered append and one required inline aggregate state/save validation. |
| [Gloaming.EventSourcing.EntityFrameworkCore.Postgres](Gloaming.EventSourcing.EntityFrameworkCore.Postgres/README.md) | Optional native committed feed, bounded transactional secondary/multi-stream projections and conditional generation cutover. References Gloaming.EntityFrameworkCore, Npgsql EF and DI abstractions; consumer-owned source/output schemas, deployment and reducers. |

[Current capabilities, consumer obligations and deferred context](docs/capabilities.md)
explain composition. Follow the selected package's README for explicit setup and errors.
The [executable consumer](../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/README.md) demonstrates adoption.
Its separate [regeneration command](../../samples/Wholesale/Worker/Maintenance/stock-regeneration.md)
demonstrates finite consumer maintenance, native conflicts, cancellation and restart.

Library tests:

- [EventSourcing.Tests](tests/EventSourcing.Tests/EventSourcing.Tests.csproj)
- [EventSourcingPostgres.Tests](tests/EventSourcingPostgres.Tests/EventSourcingPostgres.Tests.csproj) (real PostgreSQL 18.6, standalone direct JSON consumer, the committed feed)
- [EventSourcingSqlite.Tests](tests/EventSourcingSqlite.Tests/EventSourcingSqlite.Tests.csproj) and [EventSourcingSqlServer.IntegrationTests](tests/EventSourcingSqlServer.IntegrationTests/EventSourcingSqlServer.IntegrationTests.csproj) (the same event-store behaviour suite on SQLite and SQL Server 2022)
- [EventSourcingPostgres.IntegrationTests](tests/EventSourcingPostgres.IntegrationTests/EventSourcingPostgres.IntegrationTests.csproj) (projection recovery after the projecting process is killed)

PostgreSQL adoption proofs also live with [Wholesale](../../samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj).
The event-store behaviour suite in [TestSupport](tests/TestSupport/EventSourcing.TestSupport.csproj) runs on each database; its [storage tests](tests/TestSupport/Storage) use the test-owned [CounterStorage](tests/Fixtures/CounterStorage/README.md) mapping.

Run a selected project from the repository root using `dotnet test --project <path>`.
The [test guide](../../tests/README.md) lists suite ownership, selection and infrastructure needs;
[development commands](../../docs/development.md) cover native/container setup.
