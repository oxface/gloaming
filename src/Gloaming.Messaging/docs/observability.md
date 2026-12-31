# Observability

This guide is for a host that traces, measures and logs how messages are dispatched and processed. Every
storage package emits the same signals, with .NET's own `ActivitySource`, `Meter` and `ILogger`. The
packages depend on no OpenTelemetry SDK or exporter: the host subscribes and exports.

## Subscribe

The activity source and the meter are both named `Gloaming.Messaging`, and carry the package version:

```csharp
using Gloaming.Messaging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(MessagingInstrumentation.ActivitySourceName)
        .AddSource("RabbitMQ.Client.Publisher", "RabbitMQ.Client.Subscriber"))
    .WithMetrics(metrics => metrics.AddMeter(MessagingInstrumentation.MeterName));
```

Traces and metrics are independent of each other. Exporters, sampling, and the instrumentation of the broker
client, the database driver and ASP.NET Core are the host's choice. The [Delivery
sample](../samples/Delivery/README.md) sets all of it up, without an AppHost. Without a listener no span is
created, and messages are handled just the same.

## Capture and schema

An envelope carries the W3C trace context of the activity that created it, so an attempt that runs later, in
another process, can link to it. The context is diagnostic only: it identifies no tenant, producer or
person.

- `OutgoingMessage.FromPayload` takes the context of `Activity.Current`. Pass `traceParent` and `traceState`
  for another activity; a `traceState` without a `traceParent` is ignored.
- The envelopes' constructors read no activity. Construct an `OutgoingMessage` directly for a message
  without trace context. A receiving adapter passes what the transport delivered, which can be the send span
  and not the producer's. An adapter of your own should ignore a trace header of the wrong type and limit
  the size of what it reads.
- **An invalid context is dropped, and the message is accepted.** A trace parent is kept only in the
  55-character form `version-traceid-spanid-flags` in lowercase hex, with a version other than `ff` and IDs
  that aren't zero. A trace state is kept only beside a kept parent, up to 512 characters of printable ASCII
  and tab.

The outbox and inbox tables store both in the nullable columns `trace_parent` and `trace_state`. The
[comparison of a repeated delivery](inbox.md#intake-before-acceptance) leaves them out: the first intake's
context stays, and a repeat doesn't replace it. [ADR 0034](../../../docs/adr/0034-durable-json-admission.md)
has the reasons.

## Spans

| Activity | Kind | What it covers |
| --- | --- | --- |
| `gloaming.messaging.outbox.dispatch` | Internal | From the committed claim to the recorded outcome: the publication, and the completion or the failure |
| `gloaming.messaging.outbox.dispatch_batch` | Internal | The same for all messages of a dispatch together, when it asks for [more than one](outbox.md#the-batch-size) |
| `gloaming.messaging.inbox.process` | Consumer | From the selected delivery to the completion or the recorded failure. Your commit comes after it |
| `gloaming.messaging.inbox.process_batch` | Internal | The same for all deliveries of a processing step together, when it asks for [more than one](inbox.md#process-several-deliveries-in-one-transaction) |

Every attempt has its own span, under the current activity if there is one, with a link to the message's
trace context. A sampler sees the link, and an upstream span that wasn't sampled is linked too. A call that
finds no work, or whose database fails before a message is read, has no span. Cancellation can prevent an
attempt from starting. Intake has no span. Look at the driver's and the transport's own spans.

A dispatch has a batch span, which parents its attempts, and records a batch size when it asks for more than
one message, whatever number it finds. So a worker has them for every dispatch that claimed something, or
never. The same holds for a processing step that asks for more than one delivery.

| Attribute | Value |
| --- | --- |
| `messaging.operation.name` | `dispatch` or `process` |
| `messaging.message.id` | The message ID |
| `messaging.message.conversation_id` | The correlation ID, if there is one |
| `gloaming.messaging.causation_id` | The causation ID, if there is one |
| `gloaming.messaging.result` | The result, below |
| `error.type` | The exception's type, for a failure |
| `messaging.batch.message_count` | On the batch span alone: the messages that the dispatch claimed or the processing step locked |

The batch span has no result, because each message has one. Its status is Error when a dispatch throws
`OutboxOutcomeNotConfirmedException` or a processing step throws anything but a cancellation of its token, and
otherwise unset.

| Result | Meaning | Span status |
| --- | --- | --- |
| `published` | The transport accepted the message, and the completion is committed | Ok |
| `processed` | The completion is written in your transaction, **which may still fail to commit** | Ok |
| `failed` | The attempt failed, whether or not that could be recorded; also when the transport accepted the message and recording the completion failed, or when a telemetry listener that threw as the attempt started kept the message from the publisher or handler | Error |
| `claim_lost` | The transport accepted the message, but another dispatcher had claimed it | Error |
| `cancelled` | You cancelled, or the hosted worker could not [set up the delivery's scope](../Gloaming.Messaging.Hosting/README.md#process-several-deliveries-in-one-step) and logged why | Unset |

A failed publication counts as `failed` also when its claim was lost. No payload or credential becomes an
attribute. A stored row that no longer forms an envelope gives a failed attempt with only the message ID: no
link, correlation or causation.

## Logs

A dispatcher or processor logs each failure that it returns as a result, as an error with the message ID and
the operation, while the span is current. It takes an optional `ILogger`; a registered one resolves
`ILogger<T>` of its own type, such as `ILogger<PostgresOutboxDispatcher<TStore>>`.

A row that no longer forms an envelope has an entry of its own. It names the exception's type as
`FailureType` and carries no exception, because that could quote the stored value. `DeadLettered` says
whether the row was dead-lettered: a dispatcher that lost its claim meanwhile leaves the row as it is and
logs `False`. In the inbox the dead letter lasts only if your transaction commits.

An exception of a telemetry listener or of the host's logger doesn't change what a processing step returns or
throws, so the step logs it as an error of its own. One entry says that the listener threw before the handler
and kept that delivery from it: nothing is recorded, and the delivery stays eligible. When no other delivery
of the step has an outcome, the step throws the listener's exception instead.

A dispatcher or processor doesn't log what it throws. The [hosted
workers](../Gloaming.Messaging.Hosting/README.md) do that, outside the span, and a loop of your own [must do
it itself](../Gloaming.Messaging/README.md#logging-a-thrown-failure). A publisher's or handler's exception can
hold sensitive text, so filter your logs accordingly.

When the inbox worker can't set up a delivery's scope, its error entry names the delivery with
`SubscriptionKey`, `ProducerKey` and `MessageId` and carries the exception. The delivery's attempt is
`cancelled`.

## Metrics

| Instrument | Type and unit | What it measures |
| --- | --- | --- |
| `gloaming.messaging.attempts` | Counter, `{attempt}` | Finished attempts |
| `gloaming.messaging.attempt.duration` | Histogram, `s` | The time of an attempt, the recording of its outcome included |
| `gloaming.messaging.batch.size` | Histogram, `{message}` | The messages that a dispatch of more than one claimed, or that a processing step of more than one locked |

The first two measure each attempt that starts. Its duration includes the wait until its own
outcome is recorded. They carry only `messaging.operation.name` and `gloaming.messaging.result`.
The batch size counts every claimed or locked message and carries only the operation name. The metrics ignore
trace sampling. An attempt that a crash ended is not counted, nor is a call that found no work. The
histograms suggest buckets from 5 milliseconds through 10 seconds and from 1 through 1,000 messages; a view in
the host replaces them.

They show how much is attempted, what fails and how long it takes. They don't show the backlog or the time
from producer to receiver. For a backlog gauge or a health check, call the backlog
read of the [outbox](outbox-observability.md), the [inbox](inbox-observability.md) or the [due
intents](due-intents.md#backlog).

## Read a trace

A dispatch span parents the broker client's send span when the host subscribes to both.
The driver's spans for recording outcomes belong to the batch span, or to the dispatch span when the
dispatch asks for one message. In a processing step they belong to the delivery's span, whatever the size, and
the span of the lock belongs to the caller's.
A dispatch span links to the producer's activity. A process span links to the context the transport
delivers, such as the send span with RabbitMQ.Client tracing. A retry or a later
attempt is usually a trace of its own, so follow the links instead of looking for one long trace.
