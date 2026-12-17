# Durable message observability

Messaging retains optional W3C diagnostic context and instruments selected PostgreSQL
dispatch/processing attempts using native .NET APIs. It requires no OTel SDK/exporter,
Aspire host, broker, tenancy or actor library. Collection is host configuration.

## Capture and schema

Choose the producer activity explicitly where the consumer maps its outgoing message:

```csharp
await outbox.EnqueueAsync(transaction.GetDbTransaction(), OutgoingMessage.FromPayload(
    messageId, routeKey, messageName, schemaVersion, payload, serializerOptions,
    correlationId: conversationId, causationId: incomingMessageId,
    traceParent: Activity.Current?.Id,
    traceState: Activity.Current?.TraceStateString), cancellationToken);
```

This call inserts the row at once on the caller's transaction. Commit remains explicit. The
library never reads Activity.Current to populate an envelope. An incoming
adapter similarly supplies received `traceParent`/`traceState`; these identify its received
upstream context, which can differ from the producer's original context after transport
publication. MessageId remains delivery identity; correlation and causation remain business
metadata. None of these diagnostic fields establishes tenant/producer/actor admission.

Both provided tables retain nullable `trace_parent` and `trace_state` text columns; rows
without captured context remain executable. Library registration does not create tables or
perform migrations. The inserted row carries the captured context exactly as the envelope holds
it.

Inbox deduplication compares existing delivery identity and business content, **excluding
diagnostic context**. Publication retries can carry different send spans. The first committed
intake retains its context; equivalent redelivery does not overwrite it. Changed payload,
contract, tenant, correlation or cause still conflicts under the existing rules.

Envelopes retain only diagnostic context that native diagnostics can use and PostgreSQL text
can store, without rejecting otherwise valid work. A trace parent is retained only in the
55-character W3C `version-trace-id-span-id-flags` form in lowercase hex, with a version other
than `ff` and nonzero trace and span IDs; any other value, including a future-version or
malformed header, is omitted. Trace state is retained only with a retained parent, when it is
at most 512 characters (the length W3C requires vendors to propagate) of printable ASCII or
tab; otherwise it is omitted. Retained trace state stays opaque. Native
`ActivityContext.TryParse` creates links only for a valid parent; missing parents produce no
link. The adapter should still ignore wrong diagnostic header types and bound raw header
sizes. Business metadata admission remains strict: names, keys, tenant, correlation and
causation text longer than 256 UTF-16 code units or containing NUL or an unpaired surrogate are
rejected, so the correlation and causation IDs that activities copy are bounded. There is no
baggage or automatic identity propagation. See
[ADR 0046](../../../docs/adr/0046-postgresql-storable-message-admission.md).

## Activities and logs

`TraceParent` is the W3C `version-trace-id-span-id-flags` string. A trace ID alone can
group/search records, but cannot identify the particular producer span or carry its sampling
flags. Retaining the full context lets a later worker link to that span after the producer
process has exited. This is a diagnostic relationship, independent of business correlation.

`TraceState` is optional, opaque vendor-specific tracing metadata, such as information used
by a vendor's sampler. It is normally absent in this sample. We retain it with its parent
context rather than invent our own tracing protocol. A link retains that upstream state;
a fresh worker root does not automatically inherit it as its own state. Neither field is
needed for successful delivery. See the [W3C definition](https://www.w3.org/TR/trace-context/).

Subscribe to `ActivitySource` **`Gloaming.Messaging`**:

| Activity | Kind | Boundary |
| --- | --- | --- |
| `gloaming.outbox.dispatch` | Internal | After a committed claim: publication through observed fenced completion, or failure/cancellation. |
| `gloaming.inbox.process` | Consumer | After locked selection: handler and completion written in the caller's transaction; failure includes failure accounting/dead-letter state, after savepoint rollback when the handler ran. The caller's commit follows the activity. |

A link to retained context is supplied at activity creation, so samplers can inspect it.
Outbox publisher-exception accounting and consumer dead-letter decisions remain failed attempts;
they never report Published. Unconfirmed accounting and completion faults each emit a distinct
critical worker diagnostic
([fault contract](outbox-recovery.md#accounting-and-completion-faults-supervision)).
These faults add no telemetry instrument or sensitive payload attribute.
Each retry receives its own activity; an existing local ambient parent is preserved.
NoWork polls and database faults before an envelope is read do not create a message activity.
Native DB instrumentation can independently cover the selection and read. A retained envelope
that was read but cannot be decoded or validated emits a failed attempt with the retained
message ID only, without a retained trace link, correlation/causation tags or exception details
in the callable log.

Attributes are `messaging.message.id`, optional `gloaming.messaging.correlation_id` and
`gloaming.messaging.causation_id`, `gloaming.messaging.result`, and `error.type` on failure.
No payload or credentials are added as attributes. Published is reported only after observed
completion commit, and Processed after completion is written in the caller's transaction, which
the caller then commits. ClaimLost reports ambiguous recorded acceptance, and
requested cancellation is distinct from failure. Uncertain external or commit outcomes
retain the storage protocol's existing guarantees; a span does not resolve uncertainty.

Callable failure logging uses optional native ILogger dependencies while the attempt
activity remains current. The registered dispatcher and processor resolve the host's logger
from DI when one is registered; a directly constructed `PostgresOutboxDispatcher<TStore>` or
`PostgresInboxProcessor<TStore>` takes an optional logger argument. Hosted workers also log
supervision failures outside the callable activity.
Consumer exceptions may contain sensitive detail: host log filtering/retention remain
consumer policy. No logging services become mandatory.

Trace/metric attempt tracking resides in the messaging core and uses only
System.Diagnostics/Metrics. The PostgreSQL assembly uses its public
[instrumentation API](../Gloaming.Messaging/README.md#instrumenting-a-transport-or-provider)
(`MessagingInstrumentation`, `MessagingAttempt` and `MessagingCompletion`), which another
provider or transport can use to emit the same signals. The dispatch/processing implementations
determine boundaries and emit their
own generated failure logs before the attempt ends. These are operation failure logs
(including publisher or handler exceptions), not PostgreSQL engine diagnostics. Database
tracing/logging comes separately from native Npgsql/EF instrumentation. Hosted workers
retain their existing supervision logs.

## Metrics

Subscribe to native meter **`Gloaming.Messaging`**:

| Instrument | Type/unit | Meaning |
| --- | --- | --- |
| `gloaming.messaging.attempts` | Counter / `{attempt}` | One measurement per completed selected attempt, including errors/cancellation. |
| `gloaming.messaging.attempt.duration` | Histogram / seconds | Time from selected-attempt instrumentation to disposal, including failure handling. |

The only dimensions are `operation` (`dispatch`, `process`) and `result` (`published`,
`claim_lost`, `processed`, `failed`, `cancelled`). NoWork polls are excluded. Attempt metrics
do not depend on trace sampling; process termination before disposal cannot emit a finished
attempt. They do not count every committed lease, broker delivery or business effect.
No per-message/tenant/route labels, backlog gauges or alert policy are supplied by this meter.
The [outbox backlog snapshot](outbox-observability.md) is a separate callable read; a host
that wants backlog gauges or readiness builds them on it with its own meter.

## Native host and transport wiring

Subscribe in the host using the native OpenTelemetry builders. The activity source and meter
are both named `Gloaming.Messaging`, available as `MessagingInstrumentation.ActivitySourceName`
and `MessagingInstrumentation.MeterName`; no Gloaming subscription package is needed:

```csharp
using Gloaming.Messaging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

// The host's editable Aspire-style ServiceDefaults configures native logs,
// HTTP/runtime/database instrumentation and configured OTLP export.
builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(MessagingInstrumentation.ActivitySourceName)
        .AddSource("RabbitMQ.Client.Publisher", "RabbitMQ.Client.Subscriber"))
    .WithMetrics(metrics => metrics.AddMeter(MessagingInstrumentation.MeterName));
```

Trace and metric collection can be selected independently. The technical packages emit
native .NET diagnostics and have no OpenTelemetry dependency. Hosts own the SDK and
subscription configuration; the documented source and meter names are supported contracts.

Select SDK/exporter packages, resources, sampling and OTLP export in the host. A producer
can add ASP.NET Core instrumentation; DB instrumentation stays independently selectable.
Use distinct service names/instances for API and worker roles. Without an interested activity
listener, no attempt activity may be allocated; messages still execute. Unsampled upstream
context can still be linked. Gloaming does not require a recorded flag or successful export.
ServiceDefaults is editable host source, not a Gloaming requirement or a mandatory Aspire
AppHost. Other hosts can subscribe with their own native OTel setup. The sample executables
reuse the existing sample ServiceDefaults project and add only role resources and messaging
source/meter subscriptions in their Program files.

The sample RabbitMQ adapters choose the active local publication context as one coherent
parent/state pair, falling back to retained context when no activity exists. The pinned client's
native instrumentation can replace the parent with its child send context. The send span is a child of
dispatch; incoming retention therefore points to that send span. The original envelope remains unchanged. This is why duplicate
business delivery must tolerate changing tracing. No process-global propagator override is
needed. Other transports are consumer-owned adapters, not guarantees of this capability.

## Using an OpenTelemetry sink

In an [Aspire dashboard](https://aspire.dev/dashboard/overview/), or another OTLP sink:

- **Traces:** look for `gloaming.outbox.dispatch` and `gloaming.inbox.process` under the
  corresponding worker service. Inspect message/correlation/cause attributes, result, error
  status and duration. A dispatch includes native RabbitMQ send and database child spans
  when those sources are enabled. Follow span links to the originating producer/send span.
  Delayed attempts can be separate traces, rather than one long HTTP request waterfall;
  each retry has a distinct span. The upstream trace must also have been collected and
  retained to inspect its details.
- **Structured logs:** a callable attempt failure includes MessageId/Operation and the
  current trace/span identifiers. Open its associated trace to see which operation failed.
  Worker supervision logs outside an attempt need not have that context.
- **Metrics:** select `Gloaming.Messaging` and the attempt counter/duration histogram,
  split by `operation` and `result`. These reveal attempt volume, failures and time spent
  dispatching/processing. They do not reveal queue backlog or end-to-end delivery latency.

These are ordinary native .NET signals. The public instrumentation is a core trace/metric
helper covering callable dispatch and processing, not a sink, worker, SDK or logging facade.
It does not create a separate inbox intake span; the sample enables native transport and
database instrumentation around that lane. Dashboard navigation is documented behavior, not
tested.

The [host example](../samples/Delivery/README.md) supplies native OTLP configuration; no test
exports through it. In-process listeners prove the signals Gloaming emits: the
[instrumentation tests](../tests/Messaging.Tests/InstrumentationTests.cs) cover the shipped
source and meter names, attempt identity, links, result status and metrics; the
[outbox](../tests/MessagingOutboxPostgres.IntegrationTests/TelemetryTests.cs) and
[inbox](../tests/MessagingInboxPostgres.IntegrationTests/TelemetryTests.cs) telemetry tests cover
links from fresh attempts to retained context, failure logs inside the attempt, ambiguous
acceptance, rollback and unreadable envelopes. The
[broker tests](../tests/MessagingDelivery.IntegrationTests/Rendering/BrokerTests.cs) cover the
sample adapter's native send context.

The [recovery contract](worker-recovery.md) describes publication-start diagnostics and
native RabbitMQ blocked/unblocked/terminal-session events. They do not establish transport
rejection or durable disconnect accounting. Host stop and exporter timeouts do not promise
flushing or deadlines for arbitrary consumer code.

Outbox backlog/oldest-age reads are supported as described above; health checks and gauges
built on them are consumer wiring.
Inbox backlog, automatic alerts, dashboard inspection, durable telemetry, automatic
tenant/actor propagation and deployment supervision/scaling are not supplied. Typed accounting/
completion faults use native host supervision as described above. OTLP export can
target an Aspire dashboard; no test covers OTLP export or the dashboard. Publication
remains at least once; there is no exactly-once or shutdown-deadline guarantee.
