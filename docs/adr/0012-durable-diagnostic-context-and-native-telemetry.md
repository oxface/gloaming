# 0012: Durable diagnostic context and native telemetry

Date: 2026-10-10. Status: Implemented.

## Context

Separate producer/intake/processing lifetimes cannot share ambient process
context. Business delivery/conversation/cause IDs survive persistence, but cannot reconstruct
a trace relationship. Native RabbitMQ instrumentation can inject a different send context
on each publication, including repeated delivery of the same retained message.

## Decision

Retain optional W3C TraceParent/TraceState on incoming/outgoing envelopes
and provided durable rows. `OutgoingMessage.FromPayload` takes them from the current activity unless
the caller supplies them; the envelopes' constructors read no activity. These are diagnostic
metadata, separate from business identities and admission. Core references only the .NET shared
framework and `Gloaming.Json`; no mandatory OTel runtime is added.
Malformed diagnostic parents cannot reject otherwise valid business work.
Only trace context that native diagnostics can use and the database can store is retained;
other values are omitted
([the retained form](../../src/Gloaming.Messaging/docs/observability.md#capture-and-schema)).

Exclude diagnostic context from inbox duplicate comparison and keep the first committed
intake's context. Include it in immutable outgoing-envelope validation. The retained columns
are nullable, and library registration does not migrate databases.

Instrument callable dispatch and processing with native ActivitySource and Meter. Link retained
context at activity creation; use distinct attempts while preserving a
local ambient parent. Record observed completion outcomes and bounded operation/result
metrics. Optional native ILogger logging occurs while the attempt activity remains current.
SDKs, subscriptions, exporters, sampling, transport headers and monitoring policy belong to
editable hosts/adapters. No shared Gloaming host/telemetry framework is selected.

The trace and metric mechanism lives in the messaging core, internal to the outbox dispatch and
inbox processing bases (`OutboxDispatcher<TStore>` and `InboxProcessor<TStore>`) that the
PostgreSQL, SQL Server and SQLite storage packages derive
([0050](0050-messaging-storage-seam.md)); the public part is the source and meter names on
`MessagingInstrumentation`. The bases own generated failure logging and the placement of
attempt boundaries, through the `ILogger` abstraction of the .NET shared framework; the core
takes no logging package.
Operation failures and native driver and EF database diagnostics are distinct.

Consumers subscribe with native AddSource("Gloaming.Messaging") and AddMeter("Gloaming.Messaging")
calls. SDKs, exporters and sampling remain host configuration.

## Consequences

Fresh processes can recover diagnostic relationships without changing transaction ownership,
at-least-once publication or delivery/business idempotency semantics. Trace context can differ
across retries without becoming an inbox conflict.

[Outbox backlog observation](../../src/Gloaming.Messaging/docs/outbox-observability.md) is a
separate callable capability. Alert policy/dashboard UX, baggage, automatic tenant/actor
propagation and durable telemetry remain outside this diagnostic-context contract.
See [local setup and limits](../../src/Gloaming.Messaging/docs/observability.md).
