# 0021: Message transports: the broker's own client and one envelope mapping per broker

Date: 2026-10-22. Status: Implemented.

## Context

Consumers send messages through different brokers, and each broker has its own client, settings and
delivery rules. One answer is needed to what Gloaming owns between the outbox, the broker and the inbox.

Tests with a real broker and real processes reproduced two failures of a RabbitMQ worker: it went on
retrying against a channel that was closed for good, and disposing a connection waited longer than the
client's own abort timeout. Every host that kept a connection also repeated its ownership and cleanup, with
other numbers of channels and other recovery policies. A policy that belongs to the consumer doesn't require
a copy of those mechanics.

The mapping between a message envelope and AMQP properties was first left to consumers. This
repository then held four copies of it, one in the Delivery sample and three in Wholesale. They
named one header differently and read a malformed header differently.

## Decision

### The transport seam

Messaging owns the envelope, the outbox and the inbox, with their retries and dead letters. The
consumer publishes through its own `IMessagePublisher` and receives into the inbox, both with the
broker's own client. Gloaming owns no receive loop, acknowledgement, routing or topology.

A transport package holds the mapping between the envelope and the broker's message, with fixed names, and
refuses an invalid delivery with a reason, in the one `MessageEnvelopeException` that `Gloaming.Messaging`
declares. It holds a connection helper only where the client needs one.
[`Gloaming.Messaging.RabbitMQ`](../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md) has a
mapping and a session, and
[`Gloaming.Messaging.Kafka`](../../src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md) only a
mapping. Both mappings pass one shared suite. The
[Kafka recipe](../../modular-monolith-patterns/references/kafka.md) describes the application's part. A
package for a further broker is added with the first consumer that uses it.

The seam does not model these broker features:

- **Order, partitions and sessions.** The outbox promises no order, so the envelope has no ordering
  key. The consumer's publisher chooses the broker's key, and the Kafka mapping takes the record key
  from the caller. A receiver compares the entity's version.
- **Delayed delivery.** Due intents hold the message in the database, on PostgreSQL, SQL Server and
  SQLite.
- **Request and reply.** Workflows match a reply to its request.

### RabbitMQ

**An optional session owns a connection and its channels.** It opens the connection from the caller's
factory without changing it, returns the client's own `IChannel` objects, and closes everything it opened.
Confirms, exchanges, queues and acknowledgement stay with the client's API. The session references no
Generic Host and sets no exit status: a host waits for the loss and decides.

**A session reports a loss only without automatic recovery.** It then observes its connection and every
channel it owns from the moment it opens, so a loss before the wait isn't missed. With recovery on, a loss
may be temporary, so the wait is refused, and such a consumer uses only the ownership and the cleanup.

**The package owns the envelope mapping**, because the copies showed that it is the part each consumer
repeats. What happens to a refused delivery stays the consumer's choice, as does which producer, message and
tenant a queue accepts. The mapping needs no session, and a session needs no envelope.

**The header names are fixed.** A name passed as an argument was rejected: two services that use the
package could then disagree about the wire. So was reading a second spelling of the tenant header,
which would keep one sample's word in the package.

### Rejected: a transport interface

A transport interface with subscribe, receive and commit was rejected. Gloaming would run the
consumer's receive loop, and a commit means something else on each broker: RabbitMQ can acknowledge
one message, while Kafka moves a position past every earlier record of the partition.

## Consequences and limits

- Consumers reuse the handling of shutdown races, ownership and cleanup. The session exposes its connection
  for what it doesn't wrap, and a channel that the caller creates there is the caller's.
- The core and storage packages stay independent of any transport.
- A timeout or a close doesn't prove that the broker refused a message, and takes back nothing that it
  accepted. The outbox's lease and retries and the inbox's receipts apply unchanged.
- The session's timeouts bound its own steps, not a publisher or a process shutdown. The supervisor owns
  restarts, delays between them and forced termination.
- Recovery by the client is tested for a restart of the broker, not for every network or topology failure.
