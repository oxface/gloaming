# 0021: Message transports: the broker's own client and one envelope mapping per broker

Date: 2026-10-22. Status: Implemented.

## Context

Consumers send messages through different brokers, and each broker has its own client, settings and
delivery rules. One answer is needed to what Gloaming owns between the outbox, the broker and the inbox.

Real broker/process proofs reproduced two consumer failures: ordinary dispatch retry against
a permanently closed channel, and connection disposal waiting after its native abort window.
The worker fixed these with native shutdown observation and separate continuation/abort
settings. Finite journeys and WorkflowBroker repeat connection/channel ownership and cleanup
with different channel counts and recovery policies. Consumer ownership of policy does not
require duplicating those mechanics.

The mapping between a message envelope and AMQP properties was first left to consumers. This
repository then held four copies of it, one in the Delivery sample and three in Wholesale. They
named one header differently and read a malformed header differently.

## Decision

### The transport seam

Messaging owns the envelope, the outbox and the inbox, with their retries and dead letters. The
consumer publishes through its own `IMessagePublisher` and receives into the inbox, both with the
broker's own client. Gloaming owns no receive loop, acknowledgement, routing or topology.

A transport package holds the mapping between the envelope and the broker's message, with fixed names,
and refuses an invalid delivery with a reason, in the one `MessageEnvelopeException` that
`Gloaming.Messaging` declares. It holds a connection helper only where the client needs one.
[`Gloaming.Messaging.RabbitMQ`](../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md) has
a mapping and a session,
[`Gloaming.Messaging.Kafka`](../../src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md) only a
mapping. Both mappings pass
[one shared suite](../../src/Gloaming.Messaging/tests/MessagingEnvelope.Tests/EnvelopeBehaviour.cs). The
[Kafka recipe](../../modular-monolith-patterns/references/kafka.md) describes the application's part:
the client, the receive loop, offsets and topology. A package for a further broker is added with the
first consumer that uses it.

The seam does not model these broker features:

- **Order, partitions and sessions.** The outbox promises no order, so the envelope has no ordering
  key. The consumer's publisher chooses the broker's key, and the Kafka mapping takes the record key
  from the caller. A receiver compares the entity's version.
- **Delayed delivery.** Due intents hold the message in the database, on PostgreSQL and SQLite.
- **Request and reply.** Workflows match a reply to its request.

### RabbitMQ

Provide optional Gloaming.Messaging.RabbitMQ with RabbitMqSession. It opens a connection from
the caller's configured native factory without changing it, owns that connection and
explicitly created channels, returns original IChannel interfaces, applies the caller-selected
connection close window, serializes resource acquisition against disposal and attempts all
acquired cleanup. Native protocol settings such as ContinuationTimeout stay on the factory.

A nonrecovering session observes its connection and every owned channel from the moment it
opens. WaitForTerminalShutdownAsync returns the first unexpected loss, including one that
happened before the wait and on later channels; cancelling the wait is the intentional stop, and
disposal ends pending waits cancelled. Optional native logging, passed when the session opens,
records terminal/blocked/unblocked states. The package does not reference Generic Host or set
process exit status. The native host consumer awaits the loss and signals its own
StopApplication/status.

Native automatic recovery remains native configuration. Terminal observation rejects recovery-
enabled sessions; those can adopt ownership/cleanup alone. WorkflowBroker retains automatic
recovery and its separate command/reply/intake channels. Native publisher confirmations,
exchanges, routing, queue topology, acknowledgement, admission and business behavior remain
consumer/native APIs.

The package owns the mapping between an envelope and AMQP properties, because the copies showed
that it is the part each consumer repeats. RabbitMqEnvelope is two functions without state: one
from an outgoing message to native properties, one from received properties and body to an
incoming message. A delivery that is not a valid envelope is refused with a reason; what then
happens to it is the consumer's choice, as is which producer, message and tenant a queue accepts.
The mapping needs no session, and a session needs no envelope.

The header names are fixed. A name passed as an argument was rejected: two services that use the
package could then disagree about the wire. So was reading a second spelling of the tenant header,
which would keep one sample's word in the package.

The package references RabbitMQ.Client, logging abstractions and Gloaming.Messaging, whose
envelopes it maps, with no EF/workflow dependency. Existing core/EF packages remain
transport-independent. No parallel publisher, operator redrive, dead-letter or transport-manager
interface is introduced.

### Rejected: a transport interface

A transport interface with subscribe, receive and commit was rejected. Gloaming would run the
consumer's receive loop, and a commit means something else on each broker: RabbitMQ can acknowledge
one message, while Kafka moves a position past every earlier record of the partition.

## Consequences and limits

Consumers reuse shutdown race handling, resource ownership and cleanup rather than copying
the worker's policy-specific BrokerSession. The session exposes its connection for native features
it does not wrap; a channel created directly on that connection is the caller's. The caller's
native factory and the close window retain deployment choice; a factory left at its defaults gets
RabbitMQ.Client's continuation timeout. Awaiting the loss runs no consumer code on the native
callback thread; external supervision owns restart/backoff and eventual forced termination.

Timeout/close does not establish rejection or roll back external acceptance. Claim transactions,
lease fencing/expiry, identity-preserving retries and receipt lifetime remain unchanged. Native
phase timeouts do not promise arbitrary publisher/exporter or process shutdown deadlines.
Native automatic-recovery compatibility is tested for live broker application restart; every
network blackhole, permanent topology failure and whole-workflow outage is not certified.

Current setup and limits are in the package contracts for
[RabbitMQ](../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md) and
[Kafka](../../src/Gloaming.Messaging/Gloaming.Messaging.Kafka/README.md).
