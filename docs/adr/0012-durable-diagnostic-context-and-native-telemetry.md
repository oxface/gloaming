# 0012: Durable diagnostic context and .NET telemetry

Date: 2026-10-10. Status: Implemented.

## Context

A producer, an intake and a later processing step run at different times and in different processes, so they
share no ambient context. The business IDs of a message survive in the database, but they can't reconstruct
how traces relate. The instrumentation of a broker client can also inject another send context at each
publication of the same stored message.

## Decision

**An envelope carries an optional W3C trace context**, and the outbox and inbox store it. It is diagnostic
data, apart from the business IDs, and decides nothing. So an invalid trace context is dropped, and valid
business work isn't refused for it
([the form that is kept](../../src/Gloaming.Messaging/docs/observability.md#capture-and-schema)). The
comparison of a repeated delivery leaves it out, and the context of the first intake stays.

**Dispatch and processing are instrumented with .NET's own `ActivitySource`, `Meter` and `ILogger`.** Each
attempt has a span of its own, linked to the stored context, under the local activity if there is one. The
host subscribes and exports. The packages reference no OpenTelemetry SDK, and there is no shared Gloaming
package for hosts or telemetry.

**The mechanism is internal to `Gloaming.Messaging`**, in the bases that the database packages derive
([0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface)), so every database emits
the same signals. Only the names of the source and the meter are public.

## Consequences

A fresh process can recover how its work relates to a trace, without a change to transactions, delivery or
the recognition of duplicates. Trace context can differ between retries without becoming a conflict.

[Outbox backlog observation](../../src/Gloaming.Messaging/docs/outbox-observability.md) is a separate
operation. Alerts, dashboards, baggage, the propagation of tenants or actors and durable telemetry are
outside this decision. The [observability guide](../../src/Gloaming.Messaging/docs/observability.md) has the
setup, the signals and the limits.
