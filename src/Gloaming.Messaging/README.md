# Messaging family

Explicit transactional outbox, retained inbox intake and local processing, with independently
selected sequential workers. Transport configuration and business contracts belong to the consumer.

| Package | Responsibility |
| --- | --- |
| [Gloaming.Messaging](Gloaming.Messaging/README.md) | Provider-free incoming/outgoing envelopes, publication interface, storage-neutral outbox/inbox role contracts keyed by a store type, the dispatch and processing sequences the storage packages derive with their native trace/metric instrumentation, the table identity and failure rules storage packages share, keyed handler and per-store failure-policy registration, and the storage-neutral continuation runner contract. References only Gloaming.Json for payload admission. |
| [Gloaming.Messaging.Postgres](Gloaming.Messaging.Postgres/README.md) | PostgreSQL outbox and inbox storage over the caller's ADO.NET connection and transaction, without EF: enqueue, outbox leases, inbox deduplication, locked local processing, dead letters, retention, backlog diagnostics and table DDL. References Npgsql. |
| [Gloaming.Messaging.SqlServer](Gloaming.Messaging.SqlServer/README.md) | The same storage on SQL Server, without EF: `UPDLOCK, READPAST` claims and processing steps, `HOLDLOCK` intake, `OUTPUT`, dead letters, retention, backlog diagnostics and table DDL. Uses the base ADO.NET types and references no driver. |
| [Gloaming.Messaging.Sqlite](Gloaming.Messaging.Sqlite/README.md) | The same roles on SQLite, under its one database writer: one dispatcher per database, and a running inbox handler blocks every other writer. Uses the base ADO.NET types and references no driver. |
| [Gloaming.Messaging.EntityFrameworkCore](Gloaming.Messaging.EntityFrameworkCore/README.md) | The thin EF adapter: opening a context's connection for dispatch, an EF inbox handler base and the Hosting workers' connection and transaction sources; no Npgsql or worker/Hosting dependency. |
| [Gloaming.Messaging.Hosting](Gloaming.Messaging.Hosting/README.md) | Optional sequential workers over consumer-registered connection and transaction sources, polling options, fresh scopes and native host supervision; no EF dependency. |
| [Gloaming.Messaging.EntityFrameworkCore.Postgres](Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md) | Finite due-time handoff and [technical contribution sets](docs/contributions.md) for EF contexts, enqueuing through the module's outbox. |
| [Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres](Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md) | Optional retained recurring generations, bounded forward calendar planning and atomic finite-intent staging. Selects Cronos; no worker. |
| [Gloaming.Messaging.RabbitMQ](Gloaming.Messaging.RabbitMQ/README.md) | Optional native connection/channel ownership, a connection close window, terminal-shutdown waits and cleanup, and the mapping between message envelopes and AMQP properties; independent of EF/Generic Host. |
| [Gloaming.Messaging.Workflows.EntityFrameworkCore](Gloaming.Messaging.Workflows.EntityFrameworkCore/README.md) | Optional bounded continuation definitions and native EF execution: provided process table, typed runner, atomic request enqueue and concurrency. |

Each module owns its context or connection, schema/tables, publisher and registrations. The
family does not supply a global bus, shared DbContext or cross-module transaction. Core
publisher code does not need EF; the PostgreSQL, SQL Server and SQLite outboxes and inboxes need
no EF either and serve EF and plain ADO.NET callers alike; EF adapter code does not reference a
database driver. Dispatch, intake and processing are supported on PostgreSQL, SQL Server and
SQLite, each in its own package with its own SQL. Due intents, contribution sets and recurrence
are PostgreSQL packages; the workflow runner is proven on all three databases. There is no
generic provider dialect.

Start with the [durable delivery example](samples/Delivery/README.md). It keeps module
persistence separate, with an API-only producer and explicitly selected worker roles. Additional
executable [consumer policy and deployment fixtures](tests/Fixtures/README.md) belong to the
tests. Wholesale provides the larger
[request/reply composition](../../samples/Wholesale/Worker/Broker/README.md).

## Guides

| Guide | What it owns |
| --- | --- |
| [Outbox enqueue and dispatch](docs/outbox.md) | Enqueue commit rule and isolation, claim/publish/complete, publication budget, dispatch results, dispatch authority. |
| [Outbox recovery](docs/outbox-recovery.md) | Failure policy, counts and fences, unconfirmed accounting and completion, dead-letter paging and operator retry, outbox schema and grants. |
| [Outbox backlog](docs/outbox-observability.md) | The callable route snapshot, its meaning, metadata-only authority, health checks and gauges. |
| [Completed-outbox retention](docs/outbox-retention.md) | Finite cleanup batches, maintenance authority and the sender identity-history boundary. |
| [Route selection](docs/route-selection.md) | Dispatchers that claim only selected routes of a shared module outbox. |
| [Inbox setup and contract](docs/inbox.md) | Intake before acknowledgement, deduplication and conflicts, receipt generations, processing steps, handler obligations. |
| [Inbox recovery](docs/inbox-recovery.md) | Failure policy, what commits after a failure, `InboxFailureAccountingException`, dead letters and receipt-generation retry, inbox schema and grants. |
| [Processed-inbox retention](docs/inbox-retention.md) | Finite receipt cleanup and the re-execution that deleted duplicate evidence permits. |
| [Schema compatibility](docs/schema-compatibility.md) | Original-envelope deduplication and a reader-before-writer consumer rollout with an optional codec. |
| [Observability](docs/observability.md) | Retained W3C context, activity and meter names, attempt boundaries, failure logs and host exporter wiring. |
| [Worker recovery](docs/worker-recovery.md) | RabbitMQ terminal sessions, fail-stop restart, cancellation and external supervision. |
| [Due intents](docs/due-intents.md) | Occurrence staging, suppression and bounded atomic outbox handoff. |
| [Contribution sets](docs/contributions.md) | Named contributions and one completion or timeout notice. |
| [Durable continuations](docs/workflows.md) and [their deployments](docs/workflow-deployments.md) | The optional runner, its errors and limits, and retained-instance rollout. |

The [Personnel/Growth consumers](tests/Fixtures/DueTimeIntent/README.md) stage and suppress
their own due-intent generations; [due intents](docs/due-intents.md) shows a receiver's check.

## Not supported

- Receipt-only mode, permanent inbox duplicate registries, dead-letter discard, purge or payload
  editing, completed-message replay and supplied cleanup scheduling.
- Caps on executions including crashes, lost leases and ambiguous completion; lease renewal;
  parallel or batch dispatch or processing within one worker; FIFO or per-stream ordering;
  exactly-once external effects.
- Databases other than PostgreSQL, SQL Server and SQLite; transports as packages, other than the
  optional RabbitMQ session and envelope mapping; a generic local-handoff runtime.
- A safe replay cursor or snapshot boundary from dispatch order or retained delivery rows; the
  separately selected
  [EventSourcing committed feed](../Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract)
  supplies a committed feed.
- Encryption or secrets handling, baggage or initiator propagation, tenancy admission, generic
  workflow or timeout orchestration, cross-module transactions, rollout orchestration and an
  operator console.
- A required Gloaming root runtime.

## Tests

Tests run from the repository root:

```bash
dotnet test --project src/Gloaming.Messaging/tests/Messaging.Tests/Messaging.Tests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingWorkflowPostgres.Tests/MessagingWorkflowPostgres.Tests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingPostgres.Tests/MessagingPostgres.Tests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingSqlite.Tests/MessagingSqlite.Tests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingEntityFrameworkCoreSqlite.Tests/MessagingEntityFrameworkCoreSqlite.Tests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingSqlServer.IntegrationTests/MessagingSqlServer.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingOutboxPostgres.IntegrationTests/MessagingOutboxPostgres.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingDueIntentsPostgres.IntegrationTests/MessagingDueIntentsPostgres.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingContributionsPostgres.IntegrationTests/MessagingContributionsPostgres.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingRecurrencePostgres.IntegrationTests/MessagingRecurrencePostgres.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingInboxPostgres.IntegrationTests/MessagingInboxPostgres.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingDelivery.IntegrationTests/MessagingDelivery.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingRabbitMQ.IntegrationTests/MessagingRabbitMQ.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingWorkflowDeployment.IntegrationTests/MessagingWorkflowDeployment.IntegrationTests.csproj
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
```

Provider tests require a reachable Docker Engine; the SQLite suites need none. The
[storage behaviour suite](tests/StorageBehaviour/StorageBehaviour.cs) states the outbox and inbox
behaviours once; the non-EF suites run it through plain Npgsql, plain SqlClient and plain
Microsoft.Data.Sqlite, and the outbox suite, the SQL Server suite and the SQLite EF suite through
an EF context. The storage, inbox, outbox, due-intent, contribution and recurrence suites each
share one PostgreSQL container, with separate databases and bounded parallelism. Broker tests
also require RabbitMQ, and the Delivery suite's Kafka proofs start a Kafka broker; that suite
shares one container of each kind. Architecture tests remain repository-owned.

## Native Kafka adoption

The [application recipe](../../modular-monolith-patterns/kafka.md) describes native Kafka
publication and sequential durable intake over the outbox and inbox interfaces. Its adapters are
compiled code in the [Delivery sample](samples/Delivery/README.md), proven against a real
broker. This adds no Gloaming Kafka package, runtime or serializer dependency. Consumer
groups, trust, wire contracts, quarantine, retention and production topology stay with the
application.
