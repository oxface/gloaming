# Gloaming.Messaging

Durable messages between modules and services: a transactional outbox, an inbox that drops duplicates,
messages for a later time, and workflows that continue on a reply. The outbox, the inbox, the schedules and
the workflows store their rows in the transaction of your own business change. Dispatch publishes later,
outside it.

| Package | What it holds |
| --- | --- |
| [Gloaming.Messaging](Gloaming.Messaging/README.md) | The envelopes, the publisher interface, the roles that a store implements, interval schedules, workflow definitions, and the traces and metrics |
| [Gloaming.Messaging.Postgres](Gloaming.Messaging.Postgres/README.md) | The stores on PostgreSQL: outbox, inbox, dead letters, retention, backlog reads, due intents, contribution sets, recurrence and workflows |
| [Gloaming.Messaging.SqlServer](Gloaming.Messaging.SqlServer/README.md) | The stores on SQL Server: outbox, inbox, dead letters, retention, backlog reads, due intents, contribution sets, recurrence and workflows |
| [Gloaming.Messaging.Sqlite](Gloaming.Messaging.Sqlite/README.md) | The same stores as on PostgreSQL, on SQLite, which has one writer per database: one dispatcher, and a running inbox handler blocks every other writer |
| [Gloaming.Messaging.EntityFrameworkCore](Gloaming.Messaging.EntityFrameworkCore/README.md) | For EF Core on each of the three: the dispatch connection, a base class for inbox handlers, and the sources of the hosted workers |
| [Gloaming.Messaging.EntityFrameworkCore.Postgres](Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md), [Gloaming.Messaging.EntityFrameworkCore.SqlServer](Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md), [Gloaming.Messaging.EntityFrameworkCore.Sqlite](Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md) | An EF mapping of the tables, for migrations only |
| [Gloaming.Messaging.Hosting](Gloaming.Messaging.Hosting/README.md) | Hosted workers that poll the outbox, the inbox, the due intents and the recurring intents, and that delete finished rows by age |
| [Gloaming.Messaging.Cronos](Gloaming.Messaging.Cronos/README.md) | A cron calendar for recurring intents |
| [Gloaming.Messaging.RabbitMQ](Gloaming.Messaging.RabbitMQ/README.md) | The envelope as AMQP properties, and a connection with its channels |
| [Gloaming.Messaging.Kafka](Gloaming.Messaging.Kafka/README.md) | The envelope as a Kafka record |

Install the storage package of your database; it brings `Gloaming.Messaging`. The stores work with and
without EF Core. Each module owns its tables, publisher and registrations: there is no bus, no shared
context and no transaction across modules.

Start with the [first outbox](samples/FirstOutbox/README.md), one small program that needs no server. The
[Delivery sample](samples/Delivery/README.md) is a producer and a worker on EF Core, and the
[Dapper sample](samples/Dapper/) a module without EF. The [Wholesale
worker](../../samples/Wholesale/Worker/Broker/README.md) has request and reply over RabbitMQ.

## Guides

| Guide | Read it to |
| --- | --- |
| [Outbox](docs/outbox.md) | enqueue with a business change, and dispatch, also by route |
| [Outbox recovery](docs/outbox-recovery.md) | decide on failed publications, and inspect, redrive and discard dead letters |
| [Outbox backlog](docs/outbox-observability.md) | count what waits, is leased or is dead-lettered |
| [Outbox retention](docs/outbox-retention.md) | delete dispatched messages |
| [Inbox](docs/inbox.md) | store a delivery before you acknowledge it, and process it once per receipt |
| [Inbox recovery](docs/inbox-recovery.md) | decide on failed deliveries, and inspect, redrive and discard dead letters |
| [Inbox backlog](docs/inbox-observability.md) | count what each subscription still has to process, and its dead letters |
| [Inbox retention](docs/inbox-retention.md) | delete processed receipts, and know what can then run again |
| [Due intents](docs/due-intents.md) | send a message at a later time, or suppress it, and count what is pending or late |
| [Contribution sets](docs/contributions.md) | wait for several named results, or a timeout |
| [Recurring intents](docs/recurrence.md) | repeat work on a schedule |
| [Workflows](docs/workflows.md) and [their deployments](docs/workflow-deployments.md) | continue on a reply or a signal, delete completed workflows, and change a workflow that is running |
| [Schema compatibility](docs/schema-compatibility.md) | change a payload while old messages are still queued |
| [Observability](docs/observability.md) | trace, measure and log attempts |
| [Process recovery](docs/worker-recovery.md) | know what is safe when a worker or the broker stops |

## Not supported

- **Order and concurrency.** No FIFO or per-entity order. A hosted worker runs one attempt at a time,
  and only the publications of an outbox batch overlap within it. No lease is renewed.
- **Exactly-once effects outside the database.** A message can be published more than once. Executions that
  end in a crash, a lost lease or an unconfirmed completion are not capped.
- **Editing stored work.** No payload edit of dead letters and no discard of several at once, no replay of completed
  messages, and no permanent register of duplicates.
- **Retention by default.** Nothing deletes finished rows until you call an operation or register a [retention
  worker](Gloaming.Messaging.Hosting/README.md#delete-finished-rows), and there is no default period. A worker
  deletes at intervals, not at set times.
- **A replay position.** The order of dispatch or of stored rows is no safe cursor. The [committed feed of
  the event store](../Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract)
  is one.
- **Other databases and transports.** PostgreSQL, SQL Server and SQLite have stores; any other transport is
  a publisher and a receiver of your own.
- **Security of the content.** No encryption, no propagation of baggage or of the user, and no tenant
  admission.

The tests of the family are in the [test guide](../../tests/README.md).
