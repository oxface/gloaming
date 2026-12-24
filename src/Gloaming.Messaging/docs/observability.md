# Durable message observability

Messaging retains optional W3C diagnostic context and instruments the dispatch and processing
attempts of the PostgreSQL, SQL Server and SQLite storage packages using native .NET APIs. It
requires no OTel SDK/exporter, Aspire host, broker, tenancy or actor library. Collection is host
configuration.

## Capture and schema

`OutgoingMessage.FromPayload` takes the trace context of `Activity.Current`, so a message links to
the activity that created it:

```csharp
await outbox.EnqueueAsync(transaction.GetDbTransaction(), OutgoingMessage.FromPayload(
    messageId, routeKey, messageName, schemaVersion, payload, serializerOptions,
    correlationId: conversationId, causationId: incomingMessageId), cancellationToken);
```

Pass `traceParent` and `traceState` to select another activity; a `traceState` without a
`traceParent` is ignored. The envelopes' constructors read no activity, so construct an
`OutgoingMessage` directly for a message that must carry no trace context. An incoming
adapter supplies the received `traceParent`/`traceState`; these identify its received
upstream context, which can differ from the producer's original context after transport
publication. MessageId remains delivery identity; correlation and causation remain business
metadata. None of these diagnostic fields establishes tenant/producer/actor admission.

Both provided tables retain nullable `trace_parent` and `trace_state` text columns; rows
without captured context remain executable. Library registration does not create tables or
perform migrations. The inserted row carries the captured context exactly as the envelope holds
it.

[Inbox deduplication](inbox.md#intake-before-acceptance) compares delivery identity and business
content, **excluding diagnostic context**. Publication retries can carry different send spans.
The first committed intake retains its context; equivalent redelivery does not overwrite it.

Envelopes retain only diagnostic context that native diagnostics can use and the database can
store, without rejecting otherwise valid work. A trace parent is retained only in the
55-character W3C `version-trace-id-span-id-flags` form in lowercase hex, with a version other
than `ff` and nonzero trace and span IDs; any other value, including a future-version or
malformed header, is omitted. Trace state is retained only with a retained parent, when it is
at most 512 characters (the length W3C requires vendors to propagate) of printable ASCII or
tab; otherwise it is omitted. Retained trace state stays opaque. Native
`ActivityContext.TryParse` creates links only for a valid parent; missing parents produce no
link. The adapter should still ignore wrong diagnostic header types and bound raw header
sizes. Business metadata stays strictly [admitted](../Gloaming.Messaging/README.md#payload-admission),
so the correlation and causation IDs that activities copy are bounded. There is no baggage or
automatic identity propagation. See [ADR 0034](../../../docs/adr/0034-durable-json-admission.md).

## Activities and logs

`TraceParent` is the W3C `version-trace-id-span-id-flags` string. A trace ID alone can
group/search records, but cannot identify the particular producer span or carry its sampling
flags. Retaining the full context lets a later worker link to that span after the producer
process has exited. This is a diagnostic relationship, independent of business correlation.

`TraceState` is optional, opaque vendor-specific tracing metadata, such as information used
by a vendor's sampler, retained with its parent context. A link retains that upstream state;
a fresh worker root does not automatically inherit it as its own state. Neither field is
needed for successful delivery. See the [W3C definition](https://www.w3.org/TR/trace-context/).

Subscribe to `ActivitySource` **`Gloaming.Messaging`**:

| Activity | Kind | Boundary |
| --- | --- | --- |
| `gloaming.messaging.outbox.dispatch` | Internal | After a committed claim: publication through observed fenced completion, or failure/cancellation. |
| `gloaming.messaging.inbox.process` | Consumer | After locked selection: handler and completion written in the caller's transaction; failure includes failure accounting/dead-letter state, after savepoint rollback when the handler ran. The caller's commit follows the activity. |

A link to retained context is supplied at activity creation, so samplers can inspect it.
Outbox publisher-exception accounting and consumer dead-letter decisions remain failed attempts;
they never report Published. The three unconfirmed-outcome exceptions each emit a distinct
critical worker diagnostic
([fault contract](outbox-recovery.md#accounting-and-completion-faults-supervision)).
These faults add no telemetry instrument or sensitive payload attribute.
Each retry receives its own activity; an existing local ambient parent is preserved.
NoWork polls and database faults before an envelope is read do not create a message activity.
Native DB instrumentation can independently cover the selection and read. A retained envelope
that was read but cannot be decoded or validated emits a failed attempt with the retained
message ID only, without a retained trace link, correlation/causation tags or exception details
in the callable log.

Attributes are `messaging.operation.name` (`dispatch`, `process`), `messaging.message.id`,
`gloaming.messaging.result`, `error.type` on failure, and, when the envelope has them, the
correlation ID as `messaging.message.conversation_id` and the causation ID as
`gloaming.messaging.causation_id`. The `messaging.*` and `error.type` keys are those of the
[OpenTelemetry semantic conventions](https://opentelemetry.io/docs/specs/semconv/messaging/).
No payload or credentials are added as attributes. Published is reported only after observed
completion commit, and Processed after completion is written in the caller's transaction, which
the caller then commits. ClaimLost reports ambiguous recorded acceptance, and
requested cancellation is distinct from failure. Uncertain external or commit outcomes
keep the storage protocol's guarantees; a span does not resolve uncertainty.

Callable failure logging uses optional native ILogger dependencies while the attempt
activity remains current. A registered dispatcher or processor resolves `ILogger<T>` of its own
type, such as `ILogger<PostgresOutboxDispatcher<TStore>>` or
`ILogger<SqliteInboxProcessor<TStore>>`, when one is registered; a directly constructed one
takes an optional logger argument. Each logs the failures it returns as results. A
[thrown failure](../Gloaming.Messaging/README.md#logging-a-thrown-failure) is logged by its
caller; hosted workers log it outside the callable activity. Consumer exceptions may contain
sensitive detail: host log filtering/retention remain consumer policy. No logging services become mandatory.

The dispatch and processing bases in the messaging core,
[`OutboxDispatcher<TStore>` and `InboxProcessor<TStore>`](../Gloaming.Messaging/README.md#shared-sequences),
emit every storage package's attempts and failure logs, so each database emits the same
signals; the attempt API is internal to the core. The bases determine the attempt boundaries and
log the failures they return before the attempt ends.
These are operation failure logs (including publisher or handler exceptions), not database
engine diagnostics; database tracing/logging comes separately from native driver/EF
instrumentation.

## Metrics

Subscribe to native meter **`Gloaming.Messaging`**:

| Instrument | Type/unit | Meaning |
| --- | --- | --- |
| `gloaming.messaging.attempts` | Counter / `{attempt}` | One measurement per completed selected attempt, including errors/cancellation. |
| `gloaming.messaging.attempt.duration` | Histogram / `s` | Time from selected-attempt instrumentation to disposal, including failure handling. |

The histogram advises the bucket boundaries that the OpenTelemetry conventions give for messaging
durations, from 5 milliseconds through 10 seconds; a longer attempt counts above the last one. A
view in the host replaces them.

The only dimensions are `messaging.operation.name` (`dispatch`, `process`) and
`gloaming.messaging.result` (`published`, `claim_lost`, `processed`, `failed`, `cancelled`).
NoWork polls are excluded. Attempt metrics do not depend on trace sampling; process termination
before disposal cannot emit a finished attempt. They do not count every committed lease, broker
delivery or business effect.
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
subscription configuration; the documented source and meter names are supported contracts. The
source and the meter carry the package version, such as `0.4.0`.

Select SDK/exporter packages, resources, sampling and OTLP export in the host. A producer
can add ASP.NET Core instrumentation; DB instrumentation stays independently selectable.
Use distinct service names/instances for API and worker roles. Without an interested activity
listener, no attempt activity may be allocated; messages still execute. Unsampled upstream
context can still be linked. Gloaming does not require a recorded flag or successful export.
ServiceDefaults is editable host source, not a Gloaming requirement or a mandatory Aspire
AppHost. Other hosts can subscribe with their own native OTel setup. The sample executables
reuse the sample ServiceDefaults project and add role resources and messaging source/meter
subscriptions in their Program files; the producer, the only web host, also adds ASP.NET Core
instrumentation there.

The sample RabbitMQ adapters choose the active local publication context as one coherent
parent/state pair, falling back to retained context when no activity exists. The pinned client's
native instrumentation can replace the parent with its child send context. The send span is a child of
dispatch; incoming retention therefore points to that send span. The original envelope remains unchanged. This is why duplicate
business delivery must tolerate changing tracing. No process-global propagator override is
needed. Other transports are consumer-owned adapters, not guarantees of this capability.

## Using an OpenTelemetry sink

In an [Aspire dashboard](https://aspire.dev/dashboard/overview/), or another OTLP sink:

- **Traces:** look for `gloaming.messaging.outbox.dispatch` and `gloaming.messaging.inbox.process`
  under the corresponding worker service. Inspect message/correlation/cause attributes, result,
  error status and duration. A dispatch includes native RabbitMQ send and database child spans
  when those sources are enabled. Follow span links to the originating producer/send span. Delayed
  attempts can be separate traces, rather than one long HTTP request waterfall; each retry has a
  distinct span. The upstream trace must also have been collected and retained to inspect its
  details.
- **Structured logs:** a recorded attempt failure includes MessageId/Operation and the
  current trace/span identifiers. Open its associated trace to see which operation failed.
  Worker supervision logs outside an attempt need not have that context.
- **Metrics:** select `Gloaming.Messaging` and the attempt counter/duration histogram, split by
  `messaging.operation.name` and `gloaming.messaging.result`. These reveal attempt volume,
  failures and time spent dispatching/processing. They do not reveal queue backlog or end-to-end
  delivery latency.

These are ordinary native .NET signals. The instrumentation is a core trace/metric mechanism
covering callable dispatch and processing, not a sink, worker, SDK or logging facade.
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

Inbox backlog, automatic alerts, dashboard inspection, durable telemetry, automatic
tenant/actor propagation and deployment supervision/scaling are not supplied; outbox backlog
gauges and health checks are consumer wiring over the [backlog read](outbox-observability.md).
No test covers OTLP export or the dashboard.
