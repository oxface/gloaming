# Durable delivery sample

An HTTP producer that submits an export, and a worker that renders it, over PostgreSQL and RabbitMQ. The
worker is one executable with a role for each step: dispatch, receive or process.

| Code | What it shows |
| --- | --- |
| [Exports](Exports/ExportRequestCommands.cs) | A module that decides on a submission and enqueues its message in the caller's transaction |
| [Rendering](Rendering/RenderExportHandler.cs) | An inbox handler that validates the message, reads its versions 1 and 2, and creates one job per export |
| [Producer](Producer/Program.cs) | The HTTP host, which begins and commits the transaction |
| [Worker](Worker/Program.cs) | The registrations of each role, and the exit code of a failed worker |
| [Transport](Worker/Transport) | Publishers and receivers for RabbitMQ and Kafka |
| [ServiceDefaults](ServiceDefaults/Extensions.cs) | OpenTelemetry in the host, without an AppHost |

The modules own separate contexts, schemas and migration histories, and neither references the other, a host
or a broker client. They show the two ways to create a Messaging table: Exports maps its outbox with the [EF
mapping](../../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md), so EF writes the migration, and
Rendering's migration holds the [storage package's DDL](../../Gloaming.Messaging.Postgres/README.md#tables)
of its inbox.

## Run

You need two PostgreSQL databases and a RabbitMQ broker that you can throw away. The sample creates neither,
and doesn't authenticate HTTP callers. From the repository root:

```bash
export ConnectionStrings__Exports='Host=localhost;Database=exports_demo;Username=demo;Password=demo'
export ConnectionStrings__Rendering='Host=localhost;Database=rendering_demo;Username=demo;Password=demo'
export RabbitMQ__Uri='amqp://guest:guest@localhost:5672/'
export RabbitMQ__Queue='exports.render'

dotnet run --project src/Gloaming.Messaging/samples/Delivery/Worker/Messaging.Worker.csproj -- --role setup
```

Setup applies the migrations of both modules, declares the durable queue and ends. Run the producer and each
role in a terminal of its own, with the settings above:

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

The submission commits the business change and the message together, so the producer can stop then. Dispatch
publishes the message, receive commits it to Rendering's inbox before it acknowledges, and process creates
the job and completes the delivery in one transaction.

The three roles run no migration and need the tables and the queue. Each checks its Messaging table at
startup and stops when the table [differs](../../Gloaming.Messaging.Postgres/README.md#verifying-the-tables)
from what this version needs, so its login needs the `TEMPORARY` privilege on the database.

## Guarantees and limits

- **Batches.** Dispatch claims up to ten messages at once, and their publications overlap. The RabbitMQ
  publisher allows that because the client's channel does, and the Kafka publisher because Confluent's
  producer is safe for concurrent calls.
- **Repeats.** A crash after publication can deliver a message twice, and every message of a batch whose
  completion didn't commit. The inbox drops a repeat by its message ID, and Rendering's own key keeps the
  same export from getting a second job under another ID. An effect outside the database could still happen
  twice.
- **Versions.** The producer writes version 1 and the reader accepts 1 and 2, so every reader can be
  upgraded before a producer writes 2 ([schema compatibility](../../docs/schema-compatibility.md)). Nothing
  rewrites a stored payload.
- **Failures.** Dispatch retries a failed publication without an end, one second later each time. Rendering
  has [a policy](Rendering/RenderInboxFailurePolicy.cs) that retries a serialization failure or a deadlock,
  dead-letters the delivery at the third one, and dead-letters any other failure at once.
- **Refused deliveries.** Receive rejects, without requeue, what can never be accepted: an invalid envelope,
  another producer, an unsupported version, an invalid command or a payload over the inbox's budget. It logs
  the message ID and goes on. RabbitMQ discards a rejected delivery unless the queue has a dead-letter
  exchange, so configure one to keep it.
- **Stopping.** A storage or broker failure in receive, and the loss of the broker in dispatch or receive,
  stops the process with exit code 1; the unacknowledged delivery becomes available again. Restarting it is
  your supervisor's work ([process recovery](../../docs/worker-recovery.md)).
- **Credentials.** In a deployment, give each role only what it needs: the producer and dispatch the Exports
  database, receive and process the Rendering database, and only dispatch and receive the broker. Setup
  needs all three.
- **Times.** A dispatch lease is 30 seconds (`Worker__LeaseSeconds`), a publication has five seconds, and
  dispatch, receive and process each wait 100 milliseconds when they find nothing to do. Dispatch and
  process also wait one second after an attempt that throws. After a recorded failure process goes on at
  once, and so does dispatch unless the whole batch published nothing; then it waits one second.
- **Polling the queue.** Receive uses `BasicGet`, which is simple. RabbitMQ [recommends a long-lived
  consumer](https://www.rabbitmq.com/docs/consumers); with a prefetch of 1 it keeps the same order of commit
  and acknowledgement.

Set `OTEL_EXPORTER_OTLP_ENDPOINT` to export traces, metrics and logs, and `OTEL_SERVICE_NAME` to name the
process ([observability](../../docs/observability.md)). The family README lists what Messaging [doesn't
support](../../README.md#not-supported).

## Kafka adapters

[`KafkaExportPublisher`](Worker/Transport/KafkaExportPublisher.cs) and
[`KafkaRenderReceiver`](Worker/Transport/KafkaRenderReceiver.cs) carry the same message over Kafka. The
worker roles above don't use them: they run RabbitMQ.

- The publisher returns only when the broker reports the record as persisted. Its `CreateProducer` asks for
  the acknowledgement of every in-sync replica and sends each record without waiting for a batch.
- The receiver takes one record at a time and commits its inbox intake, then its position. A record that
  fails, also one that can never be accepted, stops the loop before any later record. A receiver that
  reads in groups can
  [store several records in one transaction](../../docs/inbox.md#store-several-deliveries-in-one-transaction).
- [`KafkaIntakeWorker`](Worker/KafkaIntakeWorker.cs) runs the loop on a thread of its own. A failed record
  faults the worker, which stops the host.
- `CreateConsumer` throws `ArgumentException` unless you choose `AutoOffsetReset`. A failed record is
  received again after a restart only when the group has a committed position, or the reset policy goes back
  to it. With `Latest`, Confluent's default, a group without a position starts after the record and skips
  it.

The [Kafka recipe](../../../../modular-monolith-patterns/references/kafka.md) describes the composition and
what an application decides.
