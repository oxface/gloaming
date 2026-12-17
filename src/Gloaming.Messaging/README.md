# Messaging family

Explicit transactional outbox, retained inbox intake and local processing, with independently
selected sequential workers. Transport configuration and business contracts belong to the consumer.

| Package | Responsibility |
| --- | --- |
| [Gloaming.Messaging](Gloaming.Messaging/README.md) | Provider-free incoming/outgoing envelopes, publication interface, storage-neutral outbox/inbox role contracts keyed by a store type, the table identity and failure and envelope-rebuild rules storage packages share, public native trace/metric instrumentation for transports and providers, and the storage-neutral continuation runner contract. References only Gloaming.Json for payload admission. |
| [Gloaming.Messaging.Postgres](Gloaming.Messaging.Postgres/README.md) | PostgreSQL outbox and inbox storage over the caller's ADO.NET connection and transaction, without EF: enqueue, outbox leases, inbox deduplication, locked local processing, dead letters, retention, backlog diagnostics and table DDL. References Npgsql. |
| [Gloaming.Messaging.SqlServer](Gloaming.Messaging.SqlServer/README.md) | The same storage on SQL Server, without EF: `UPDLOCK, READPAST` claims and processing steps, `HOLDLOCK` intake, `OUTPUT`, dead letters, retention, backlog diagnostics and table DDL. Uses the base ADO.NET types and references no driver. |
| [Gloaming.Messaging.Sqlite](Gloaming.Messaging.Sqlite/README.md) | The same roles on SQLite, under its one database writer: one dispatcher per database, and a running inbox handler blocks every other writer. References Microsoft.Data.Sqlite. |
| [Gloaming.Messaging.EntityFrameworkCore](Gloaming.Messaging.EntityFrameworkCore/README.md) | The thin EF adapter: opening a context's connection for dispatch, an EF inbox handler base, ready-made worker delegate bodies and the provided-table mapping check; no Npgsql or worker/Hosting dependency. |
| [Gloaming.Messaging.Hosting](Gloaming.Messaging.Hosting/README.md) | Optional sequential workers over consumer-supplied connections and transactions, polling options, fresh scopes, keyed handler and failure-policy registration and native host supervision; no EF dependency. |
| [Gloaming.Messaging.EntityFrameworkCore.Postgres](Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md) | Finite due-time handoff and [technical contribution sets](docs/contributions.md) for EF contexts, enqueuing through the module's outbox. |
| [Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres](Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md) | Optional retained recurring generations, bounded forward calendar planning and atomic finite-intent staging. Selects Cronos; no worker. |
| [Gloaming.Messaging.RabbitMQ](Gloaming.Messaging.RabbitMQ/README.md) | Optional native connection/channel ownership, phase timeouts, terminal observation and cleanup; independent of core/EF/Generic Host. |
| [Gloaming.Messaging.Workflows.EntityFrameworkCore](Gloaming.Messaging.Workflows.EntityFrameworkCore/README.md) | Optional bounded continuation definitions and native EF execution: provided process table, typed runner, atomic request enqueue and concurrency. |

Each module owns its context or connection, schema/tables, publisher and registrations. The
family does not supply a global bus, shared DbContext or cross-module transaction. Core
publisher code does not need EF; the PostgreSQL, SQL Server and SQLite outboxes and inboxes need
no EF either and serve EF and plain ADO.NET callers alike; EF adapter code does not reference a
database driver. Dispatch, intake and processing are supported on PostgreSQL, SQL Server and
SQLite, each in its own package with its own SQL. Due intents, contribution sets and recurrence
are PostgreSQL packages, and the workflow runner is proven only on PostgreSQL. There is no
generic provider dialect.

Start with [setup, guarantees and unsupported capabilities](docs/capabilities.md) and the
[durable delivery example](samples/Delivery/README.md). It keeps module persistence separate,
with an API-only producer and explicitly selected worker roles. Additional executable
[consumer policy and deployment fixtures](tests/Fixtures/README.md) belong to the tests.
Wholesale provides the larger [request/reply composition](../../samples/Wholesale/Worker/Broker/README.md).
See [inbox setup and transaction ownership](docs/inbox.md).
See [worker recovery and shutdown](docs/worker-recovery.md) for shared RabbitMQ lifecycle
mechanics, consumer-selected fail-stop/native recovery, restart and cancellation obligations.
See [failed inbox work and authorized retry](docs/inbox-recovery.md) for durable failure
accounting, unreadable-envelope recovery, receipt-generation/revision-conditional retry
and schema and grant obligations.
See [outbox dead letters and operator retry](docs/outbox-recovery.md) for envelope rebuild and
publication failures, lease fencing, acceptance uncertainty, inspection, supervision and grants.
See [outbox backlog](docs/outbox-observability.md) for the callable route snapshot, its use in
consumer health checks and gauges, and metadata-only authority.
See [completed-outbox retention](docs/outbox-retention.md) for an authorized, finite cleanup
batch, separate maintenance credentials and the sender identity-history boundary.
See [processed-inbox retention](docs/inbox-retention.md) for finite cleanup, receipt generations
and the explicit possibility of delivery re-execution once duplicate evidence is deleted.
See [retained-message schema compatibility](docs/schema-compatibility.md) for an optional existing
JSON codec, original-envelope deduplication and a concrete reader-before-writer consumer rollout.
See [durable continuation setup and consumer ownership](docs/workflows.md) for the optional runner.
See [finite durable due-time intents](docs/due-intents.md) for explicit occurrence staging,
suppression and bounded atomic outbox handoff. The test-owned
[Personnel/Growth consumers](tests/Fixtures/DueTimeIntent/README.md) preserve their own
generation, relevance and receiver policy.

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

Provider tests require a reachable Docker-compatible runtime; the SQLite suites need none. The
[storage behaviour suite](tests/StorageBehaviour/StorageBehaviour.cs) states the outbox and inbox
behaviours once; the non-EF suites run it through plain Npgsql, plain SqlClient and plain
Microsoft.Data.Sqlite, and the outbox suite, the SQL Server suite and the SQLite EF suite through
an EF context. The storage, inbox, outbox,
due-intent, contribution and recurrence suites each share one PostgreSQL container, with separate
databases
and bounded parallelism. Broker tests also require RabbitMQ, and the Delivery suite's Kafka
proofs start a Kafka broker; that suite shares one container of each kind. Architecture tests
remain repository-owned.

See [durable message observability](docs/observability.md) for optional W3C context and its columns, native
activity/meter names, failure logs and host-owned exporter configuration.

See [outbox route selection](docs/route-selection.md) when independently composed publishers share one module outbox.

## Native Kafka adoption

The [application recipe](../../modular-monolith-patterns/kafka.md) describes native Kafka
publication and sequential durable intake over the existing interfaces. Its adapters are
compiled code in the [Delivery sample](samples/Delivery/README.md), proven against a real
broker. This adds no Gloaming Kafka package, runtime or serializer dependency. Consumer
groups, trust, wire contracts, quarantine, retention and production topology stay with the
application.
