# Gloaming.Messaging.Kafka

`KafkaEnvelope` maps an outgoing message to a Kafka record, and a record to an incoming message. It is two
functions without state and nothing to register.

## When to use it

Your messages travel over Kafka and you produce and consume with
[Confluent.Kafka](https://github.com/confluentinc/confluent-kafka-dotnet), whose `Message<byte[], byte[]>`
is the record in both signatures. The producer, the consumer and the receive loop [stay with
you](#what-stays-with-you).

## Install

```bash
dotnet add package Gloaming.Messaging.Kafka
```

It brings `Gloaming.Messaging` and Confluent.Kafka, and no hosting, storage or schema registry package.

## Example

Create a record with `ToMessage` and produce it:

```csharp
using Confluent.Kafka;
using Gloaming.Messaging;
using Gloaming.Messaging.Kafka;

var record = KafkaEnvelope.ToMessage(
    message,
    "exports",
    recordKey: Encoding.UTF8.GetBytes(message.MessageId.ToString()),
    Activity.Current);
var report = await producer.ProduceAsync(topic, record, token);
if (report.Status != PersistenceStatus.Persisted)
    throw new InvalidOperationException($"Kafka reported {report.Status}.");
```

Read a record back with `Read`, naming the only producer that the topic is trusted to carry:

```csharp
IncomingMessage message;
try
{
    message = KafkaEnvelope.Read(result.Message, "exports");
}
catch (MessageEnvelopeException invalid)
{
    logger.LogWarning("Record refused at {Position}: {Reason}.",
        result.TopicPartitionOffset, invalid.Reason);
    throw; // Or keep the record elsewhere, then commit its position.
}
```

## Guides

- [Delivery sample](../samples/Delivery/README.md#kafka-adapters): a publisher for the outbox, and a
  receiver that commits a record's position after its inbox intake.
- [Kafka in the application patterns](../../../modular-monolith-patterns/references/kafka.md): topics, keys,
  consumer groups and refused records in a modular application.
- [Inbox intake](../docs/inbox.md#intake-before-acceptance): what a receiver does with the message.

## Record key

The envelope has no ordering or partition key, so the key is your argument. The record holds the array you
pass, not a copy, so don't change it before the record is produced. Pass one of these:

- **The message ID,** as above, keeps a repeated publication in the partition of the original, while the
  topic's number of partitions stays the same.
- **An entity's key,** such as an order ID, keeps that entity's records in one partition, on the same
  condition.
- **`null`** lets the client choose the partition.

None of them gives order. The outbox promises none, so a later message can reach the partition first. Let a
message about state carry the entity's version, and let the receiver ignore an older one. For the same
reason, compaction on an entity's key can keep an older state. `Read` doesn't read the key.

## On the wire

The names are fixed. Every header is UTF-8 text:

| Envelope | Kafka |
| --- | --- |
| `MessageId` | Header `message-id`, as GUID text |
| `MessageName` | Header `message-name` |
| Producer key, an argument of both functions | Header `producer-module` |
| `SchemaVersion` | Header `schema-version`, in decimal digits |
| `TenantKey` | Header `tenant-key` |
| `CorrelationId` | Header `correlation-id` |
| `CausationId` | Header `causation-id` |
| `TraceParent` and `TraceState` | Headers `traceparent` and `tracestate` |
| `Payload` | The value, as JSON text in UTF-8 |

An absent optional value writes no header, and the route key is never written. The names that
[Gloaming.Messaging.RabbitMQ](../Gloaming.Messaging.RabbitMQ/README.md#envelope-mapping) also writes as
headers are the same there. The activity passed to `ToMessage` replaces the message's own trace context as a
whole.

Headers count toward the record size that the client, topic and broker allow, about 1 MB unless configured.
An outbox accepts payloads up to 1 MiB unless set, so align the two limits.

## What is refused

`Read` throws `MessageEnvelopeException`, which
[Gloaming.Messaging](../Gloaming.Messaging/README.md#envelopes) declares for every transport, for a record
that is not a valid envelope. Reading it again can't succeed. Its `Reason` names the invalid part:

| Reason | The record |
| --- | --- |
| `InvalidMessageId` | has no message ID, or one that is not a GUID or is empty |
| `UnexpectedProducer` | names no producer, or another one than you expect |
| `InvalidSchemaVersion` | has no version, or one that is not a positive 32-bit integer in decimal digits |
| `InvalidText` | has no message name, or a name, tenant key, correlation ID or causation ID that `IncomingMessage` doesn't admit |
| `InvalidPayload` | has no value, as a deletion marker has none, or a value that is not JSON that `IncomingMessage` admits |

Kafka's headers add these rules:

- One of the first seven headers that repeats, or is not UTF-8, is refused with the reason of its part.
- A null value counts as absent; an empty one doesn't. An empty `tenant-key` is refused, not read as no
  tenant.
- A header with another name is ignored, so you can add your own to the record. Names match exactly:
  `Tenant-Key` is another name.
- Trace context never refuses a record; if it is not valid, it is dropped. The last one is read, because
  client instrumentation appends the context of its send span. When `traceparent` repeats, a `tracestate`
  before the last one belongs to another trace and is dropped.

Whether the message's name, version and tenant are acceptable here is your check, after `Read`. The producer
header is a claim, not authentication: broker permissions decide who can produce.

## What stays with you

- The producer and consumer, with their settings, credentials and lifetime. For a dispatcher that awaits
  each record, set the producer's `LingerMs` to 0: the client's default holds a record back to batch it
  with later ones, and that dispatcher sends none until this one is acknowledged. When you publish many
  records at once, choose the linger for that load instead.
- Topics, partitions, consumer groups and retention.
- Delivery reports: only `Persisted` means that the broker has the record.
- The receive loop and the position. Commit a record's position only after its inbox intake commits; a
  committed position moves past every earlier record of the partition.
- What happens to a refused record. Kafka has no rejection: you stop at the record, or commit a position
  past it.
