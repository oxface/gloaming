# 0021: Optional native RabbitMQ session lifecycle

Date: 2026-10-22. Status: Implemented.

## Context

Real broker/process proofs reproduced two consumer failures: ordinary dispatch retry against
a permanently closed channel, and connection disposal waiting after its native abort window.
The worker fixed these with native shutdown observation and separate continuation/abort
settings. Finite journeys and WorkflowBroker repeat connection/channel ownership and cleanup
with different channel counts and recovery policies. Consumer ownership of policy does not
require duplicating those mechanics.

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
queue topology, wire mappings, admission and business behavior remain consumer/native APIs.

The package references only RabbitMQ.Client and logging abstractions, with no Messaging
core/EF/workflow dependency. Existing core/EF packages remain transport-independent. No
parallel publisher, operator retry, dead-letter or transport-manager interface is introduced.

## Consequences and limits

Consumers reuse shutdown race handling, resource ownership and cleanup rather than copying
the worker's policy-specific BrokerSession. The caller's native factory and the close window
retain deployment choice; a factory left at its defaults gets RabbitMQ.Client's continuation
timeout. Awaiting the loss runs no consumer code on the native callback thread; external
supervision owns restart/backoff and eventual forced termination.

Timeout/close does not establish rejection or roll back external acceptance. Claim transactions,
lease fencing/expiry, identity-preserving retries and receipt lifetime remain unchanged. Native
phase timeouts do not promise arbitrary publisher/exporter or process shutdown deadlines.
Native automatic-recovery compatibility is tested for live broker application restart; every
network blackhole, permanent topology failure and whole-workflow outage is not certified.

Current setup and limits are in the
[package contract](../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md).
