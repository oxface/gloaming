# Transport-independent message envelopes

Package-free .NET 10 incoming/outgoing envelopes, `IMessagePublisher` and internal native
messaging trace/metric instrumentation. No EF, hosting, transport,
tenancy, actor identity or event-sourcing dependency.

```csharp
var message = OutgoingMessage.FromPayload(
    Guid.NewGuid(), "exports.render", "exports.render", 1,
    new RenderExportV1(request.Id, request.Pages), jsonOptions);
```

Consumers choose stable delivery IDs, logical RouteKey values, exact durable names/schema
versions, explicit JSON policy and optional opaque TenantKey/CorrelationId/CausationId. IDs must be nonempty, names/routes
nonblank, schema positive and payload defined/non-null. Optional metadata must be nonblank
when supplied.
Accepted strings are preserved. The constructor clones JSON; the source JsonDocument may
then be disposed. Get-only properties prevent mutation through record `with` syntax.

Typed construction returns a non-generic envelope, so payload types stop at the serialization
boundary. The caller supplies JsonSerializerOptions; converters and native type metadata remain
consumer choices. Already serialized JSON or Events.Serialization output uses the constructor.

Implement `IMessagePublisher.PublishAsync(OutgoingMessage,CancellationToken)`. Return only
after the adapter's documented acceptance condition; propagate publication errors and honor
cancellation. A successful return does not mean a receiver's business workflow completed.
Delivery may repeat with the same MessageId. Routes, credentials, transport lifetime and
confirmation policy remain explicit consumer code. No publisher is globally registered.

MessageId identifies one delivery and survives retries. Correlation groups related work;
causation identifies the immediate message/command causing new work. Neither is a replacement
for MessageId or business-operation idempotency. Optional correlation/causation are retained
through storage and publication. A handler's new reply commonly inherits CorrelationId and
uses the incoming MessageId as CausationId; no ambient metadata runtime supplies this automatically.

IncomingMessage adds ProducerKey, assigned by the receiving adapter after validating its
trusted transport binding. Its payload is cloned before the transport document/buffer is
released. It carries no native delivery tag/channel or physical route. A subscription belongs
to receiver registration, not untrusted payload data. Neither producer/tenant metadata nor
constructing an envelope authenticates a producer or admits a tenant.

InboxMessageConflictException identifies delivery identity reused with incompatible retained
content, with SubscriptionKey/ProducerKey/MessageId properties and no payload/tenant details
in its error text. See [the complete contract](../docs/capabilities.md).

## Payload admission

A payload supports at most 64 nested JSON containers and at most 1 MiB (1,048,576 bytes) of
canonical JSON. Both constructors and `FromPayload` reject either violation with
`JsonException`, before inbox intake or outbox staging, even when producer serializer/parser
options allow more. The limit is a fixed constant, not an option.

Canonical size is the UTF-8 length of the text PostgreSQL renders from the stored JSONB value,
which every retained reader materializes. It is computed from the parsed tokens, without
expanding numbers:

- Separators count as `, ` and `: `; other input whitespace is not counted.
- Numbers count in full positional notation with their input scale: `1e131000` counts as
  131,001 bytes, `1.5e-3` as `0.0015` and `1.50` as `1.50`. A compact exponent cannot
  therefore become a large retained payload.
- Strings count after decoding escapes. Quote, backslash and control characters are re-escaped
  as JSONB output escapes them; other characters count as UTF-8.
- Duplicate object properties all count, although JSONB keeps only the last one. This
  approximation never undercounts. The count assumes a UTF-8 database encoding.

Typed and pre-serialized payloads follow the same rule. Raw input whitespace is not counted,
so consumers still bound raw transport bodies and collection sizes.
Transport adapters that parse a body into `IncomingMessage` see the same `JsonException` as
for excess depth; classify it as an invalid envelope before acknowledging.

The budget applies wherever an envelope is constructed, including due-intent release,
contribution completion and PostgreSQL inbox/outbox readback. PostgreSQL
[inbox recovery](../docs/inbox-recovery.md) and [outbox recovery](../docs/outbox-recovery.md)
can stop an unreadable retained row without processing or publishing it.
[Due-intent suppression](../docs/due-intents.md#eligibility-suppression-and-handoff) does not
need a valid envelope. These recovery paths do not relax admission or migrate retained data.

## Observability

See [durable message observability](../docs/observability.md) for optional W3C context, schema upgrades, native
activity/meter names, failure logs and host-owned exporter configuration.
The PostgreSQL operations use core instrumentation through internal friend access and
emit their own optional ILogger failure logs. The core has no logging or OTel dependency.
