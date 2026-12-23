# 0021: Optional native RabbitMQ session and envelope mapping

Date: 2026-10-22. Status: Implemented.

## Context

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
transport-independent. No parallel publisher, operator retry, dead-letter or transport-manager
interface is introduced.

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

Current setup and limits are in the
[package contract](../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md).
