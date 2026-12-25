# Durable delivery example

One Exports producer API and one worker executable with separately selected dispatch,
receive and process roles. Exports and Rendering own separate DbContexts, schemas and
migration histories. They show the two ways to create a Messaging table: Exports maps its outbox
with the [EF mapping](../../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md), so EF writes the
migration, and Rendering's migration holds the
[storage package's DDL](../../Gloaming.Messaging.Postgres/README.md#tables) for its inbox. Neither
module references the other, a host, a broker client or worker hosting. The producer's dependency
graph also excludes the optional Gloaming worker package.

| Code | Consumer responsibility |
| --- | --- |
| [Exports](Exports/ExportRequestCommands.cs) | Decide submission from tracked state; enqueue a directed command in the caller's transaction. Ordinary JSON, no event codec. |
| [Rendering](Rendering/RenderExportHandler.cs) | Validate the incoming command and apply local idempotent business effects. Opt into the Events.Serialization codec for v1 → v2 decoding. |
| [Producer](Producer/Program.cs) | HTTP validation, native transaction/save/commit, and response mapping. |
| [Worker](Worker/Program.cs) | Explicit setup or one runtime role, polling, scopes and native StopHost supervision. |
| [Transport](Worker/Transport) | Consumer routing, metadata validation, publisher confirmation and acknowledgement after durable intake, for RabbitMQ and for Kafka. |
| [ServiceDefaults](ServiceDefaults/Extensions.cs) | Editable native telemetry wiring; no AppHost or Gloaming runtime is required. |

## Run

Supply disposable PostgreSQL databases and a RabbitMQ broker; this example does not
provision services or authenticate HTTP callers. From the repository root:

```bash
export ConnectionStrings__Exports='Host=localhost;Database=exports_demo;Username=demo;Password=demo'
export ConnectionStrings__Rendering='Host=localhost;Database=rendering_demo;Username=demo;Password=demo'
export RabbitMQ__Uri='amqp://guest:guest@localhost:5672/'
export RabbitMQ__Queue='exports.render'

dotnet run --project src/Gloaming.Messaging/samples/Delivery/Worker/Messaging.Worker.csproj -- --role setup
```

Setup is a finite operation: apply module migrations and declare the durable queue. It
seeds no business work. Run the producer and each worker role in separate terminals with
the settings above:

```bash
export ASPNETCORE_URLS='http://127.0.0.1:5080'
dotnet run --project src/Gloaming.Messaging/samples/Delivery/Producer/Messaging.Producer.csproj
dotnet run --project src/Gloaming.Messaging/samples/Delivery/Worker/Messaging.Worker.csproj -- --role dispatch
dotnet run --project src/Gloaming.Messaging/samples/Delivery/Worker/Messaging.Worker.csproj -- --role receive
dotnet run --project src/Gloaming.Messaging/samples/Delivery/Worker/Messaging.Worker.csproj -- --role process
```

```bash
curl -i http://127.0.0.1:5080/exports -H 'Content-Type: application/json' \
  -d '{"id":"c2f79e58-17d2-4b8c-aa1a-e9d6da90cbee","pages":3}'
curl -i http://127.0.0.1:5080/exports/c2f79e58-17d2-4b8c-aa1a-e9d6da90cbee/submit \
  -H 'Content-Type: application/json' -d '{"expectedVersion":1}'
```

Submission commits the business change and outgoing envelope together. The API can then stop;
dispatch publishes, receive commits the inbox before acknowledgement, and process commits a
RenderJob with completion of the retained delivery. Runtime roles require existing tables/queue and
do not run migrations. Each role also verifies its Messaging table at startup and stops when the
table [differs](../../Gloaming.Messaging.Postgres/README.md#verifying-the-tables) from this
version's DDL text, so its login needs the `TEMPORARY` privilege on the database. Deploy each role
with only its required connection strings and queue authority.

## Guarantees and limits

The worker host selects native StopHost supervision and one operation at a time per role.
StopHost rethrows a hosted worker's fault from `RunAsync`; the worker catches it and exits with 1.
Dispatch leases default to 30 seconds (`Worker__LeaseSeconds`); native publication has a
five-second deadline. Idle polling is 100 ms, ordinary failure delay one second. Rendering
owns its failure budget and classification; dispatch keeps indefinite publisher retries.
Broker sessions disable automatic recovery and stop their host after terminal failure.
The deployment owns restart/backoff, credentials/TLS, admission and shutdown deadlines.

The receive role polls the queue with `BasicGet` as a deliberate simplification. A production
consumer would normally subscribe with a long-lived `BasicConsume` consumer, which
[RabbitMQ recommends](https://www.rabbitmq.com/docs/consumers) over polling. With a prefetch
of 1, the sample's choice for sequential processing, a consumer keeps the same
commit-before-acknowledgement order without idle polling.

The receive role rejects a permanently inadmissible delivery without requeue: invalid
transport metadata, a foreign producer, an unsupported schema, a malformed body or a render
command that fails validation. It logs only the parsed message ID and continues with later
work. Configure a dead-letter exchange for the queue, for example with a RabbitMQ policy, to
retain rejected deliveries for inspection; without one, RabbitMQ discards them. Storage and
broker failures remain recoverable: the role stops without acknowledgement, and channel
closure makes the delivery available again after restart.

A crash after publication can repeat a delivery. Retained inbox identity suppresses repeated
local handling; Rendering's business key independently prevents duplicate jobs. There is no
external exactly-once guarantee. The producer writes schema v1, and the readers accept v1 and
v2: upgrade every reader before a producer writes v2. The library never rewrites retained
payloads.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_SERVICE_NAME` to select native OTLP export.
The hosts subscribe directly to `Gloaming.Messaging` sources/meters and native RabbitMQ/Npgsql
instrumentation. See [observability](../../docs/observability.md),
[worker recovery](../../docs/worker-recovery.md), [schema compatibility](../../docs/schema-compatibility.md)
and what the family [does not support](../../README.md#not-supported).

## Kafka adapters

[`KafkaExportPublisher`](Worker/Transport/KafkaExportPublisher.cs) and
[`KafkaRenderReceiver`](Worker/Transport/KafkaRenderReceiver.cs) carry the same command over
Kafka. The publisher's producer requests acknowledgement from every in-sync replica
(`Acks.All`) and is idempotent; the publisher returns only when the broker reports the record
persisted. The receiver commits a record's inbox intake and then its position, one record at a
time. At a failure, including an inadmissible record, that consumer attempt stops without
processing later records. [`KafkaIntakeWorker`](Worker/KafkaIntakeWorker.cs) hosts the loop on
a thread of its own, closes the consumer when it ends and fails stop: a failed record faults
the worker and stops the host. A failure
before `Commit(record)` leaves the position where it was; an exception from that call leaves
its outcome uncertain, which is safe because the intake has already committed. Across a
restart, a failed record is received again only if the group has a usable committed position
or the host's reset policy replays retained records, so `CreateConsumer` requires the host to
choose `AutoOffsetReset`. The proofs use `Earliest`; under `Latest`, Confluent's default, a
group with no position or one out of range starts after the record, so an unaccepted record is
skipped. The worker roles above still run RabbitMQ; the Kafka worker runs in the
[Kafka proofs](../../tests/MessagingDelivery.IntegrationTests/Rendering/KafkaTests.cs). The
[Kafka recipe](../../../../modular-monolith-patterns/references/kafka.md) describes the composition, its
policies and limits.

## Proof ownership

```bash
dotnet test --project src/Gloaming.Messaging/tests/MessagingDelivery.IntegrationTests/MessagingDelivery.IntegrationTests.csproj
dotnet test --project src/Gloaming.Messaging/tests/MessagingWorkflowDeployment.IntegrationTests/MessagingWorkflowDeployment.IntegrationTests.csproj
```

The delivery suite retains transaction/adoption, migration, schema, broker, operational and
process proofs. Linux child processes run against real PostgreSQL/RabbitMQ containers: a
processor killed inside its transaction and its replacement, a confirmed publisher killed before
completion with lease expiry and deduplicated redelivery, live broker loss followed by fresh
roles, and an accounting fault that the running worker retries until repair. They exercise this
composition, not external exactly-once effects, throughput or an external deployment
supervisor. The Kafka proofs run in process against PostgreSQL and an `apache/kafka` container.
They need Docker Engine. Tests use private databases, queues
and topics and terminate only their own processes.

The [workflow deployment fixture](../../tests/Fixtures/WorkflowDeployment/README.md)
supplies literal input and reply JSON. Its test hooks are consumer proof code.
