# Transport-independent message envelopes

Transport-independent .NET 11 incoming/outgoing envelopes, `IMessagePublisher`, the
storage-neutral [outbox and inbox role contracts](#role-contracts) and native messaging
trace/metric instrumentation for transports and providers. The only dependency is
[Gloaming.Json](../../Gloaming.Json/README.md) for payload and text admission. No EF, hosting,
transport, tenancy, actor identity or event-sourcing dependency.

It also holds the storage-neutral runner contract of
[durable continuations](../docs/workflows.md): `IWorkflow<TStart,TState>`, `WorkflowKey`,
`WorkflowSnapshot<TState>` and `WorkflowStatus`, in the `Gloaming.Messaging.Workflows` namespace.
The EF runner that implements it is
[Gloaming.Messaging.Workflows.EntityFrameworkCore](../Gloaming.Messaging.Workflows.EntityFrameworkCore/README.md).

```csharp
var message = OutgoingMessage.FromPayload(
    Guid.NewGuid(), "exports.render", "exports.render", 1,
    new RenderExportV1(request.Id, request.Pages), jsonOptions);
```

Consumers choose stable delivery IDs, logical RouteKey values, exact durable names/schema
versions, explicit JSON policy and optional opaque TenantKey/CorrelationId/CausationId. IDs must be nonempty, names/routes
nonblank, schema positive and payload defined/non-null. Optional metadata must be nonblank
when supplied. Names, routes, producer keys and optional metadata have at most 256 UTF-16 code
units and cannot contain NUL or an unpaired UTF-16 surrogate, which PostgreSQL text cannot
store; constructors reject them with `ArgumentException`.
Accepted strings are preserved. The constructor clones JSON; the source JsonDocument may
then be disposed. Both envelopes are sealed classes with get-only properties.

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

## Role contracts

The outbox and inbox roles are storage-neutral interfaces in the `Gloaming.Messaging` namespace.
A storage package implements them: the
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md) packages do. Each takes a type
parameter `TStore`, the key that names one module's
registration. EF consumers use their context type by convention; Gloaming never resolves the
key to a store.

| Role | Operation | Transaction |
| --- | --- | --- |
| `IOutbox<TStore>` | `EnqueueAsync(transaction, message, ct)` inserts the message at once. | The caller's; the caller commits. |
| `IOutboxDispatcher<TStore>` | `DispatchNextAsync(connection, ct)` claims, publishes and completes one message. | Its own short transactions on the caller's open connection. |
| `IInbox<TStore>` | `ReceiveAsync(transaction, subscriptionKey, message, ct)` retains intake. | The caller's (ReadCommitted on PostgreSQL and SQL Server); the caller commits. |
| `IInboxProcessor<TStore>` | `ProcessNextAsync(transaction, subscriptionKey, handler, ct)` processes one delivery. | The caller's (ReadCommitted on PostgreSQL and SQL Server); the caller commits. |
| `IInboxHandler<TStore>` | `HandleAsync(InboxDelivery, ct)` applies local effects. | The step's transaction, in `InboxDelivery.Transaction`. |
| `IOutboxDeadLetters<TStore>`, `IInboxDeadLetters<TStore>` | `ListAsync`, `GetAsync` and `RetryAsync`. | The caller's; the caller commits. |
| `IOutboxFailurePolicy<TStore>`, `IInboxFailurePolicy<TStore>` | `Decide` returns a retry or dead-letter decision. | None. |

Results, options, failures, failure decisions, dead-letter records, pages and queries, the
accounting and completion exceptions, `MessagingFailureCodes` and `OutboxBacklogSnapshot` live
here too.

Enqueue writes the row before the caller's other writes are saved. Commit only when every write
in the transaction succeeded: a caller that catches a failed save and commits anyway commits
the message. An EF caller begins its transaction through the context and passes
`GetDbTransaction()`:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Decide and change business state.
await outbox.EnqueueAsync(transaction.GetDbTransaction(), message, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The dispatcher begins its own transactions with ADO.NET on the connection it receives. It
never opens, closes or disposes that connection. The processing step runs in the caller's
transaction: it locks one delivery, sets a savepoint, calls the handler, then records
completion, or rolls back to the savepoint and records the failure. This package registers
nothing. The optional [hosting package](../Gloaming.Messaging.Hosting/README.md) supplies
workers and DI registration of handlers and failure policies.

### Shared storage rules

These public rules serve storage package authors; each storage package keeps its own SQL,
locking and fences, and the rules never call back into storage.

- `StorageTable(schema, name)` is the schema-qualified identity of one outbox or inbox table. It
  rejects a null or blank name or one containing NUL with `ArgumentException` and keeps both
  names exactly as given; each database package quotes them with its own rule and may reject
  names its database cannot hold.
- `MessagingFailureRules.IsCode` checks only that a failure code is nonblank and at most
  `MaximumCodeLength` (128) UTF-16 code units. Consumers must supply codes the selected provider
  can store; for [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#failure-codes), that excludes
  NUL and unpaired surrogates. `Normalize` turns an inbox or outbox policy's decision into an
  `AccountedFailure` code and delay, throwing `InvalidOperationException` for a null or unknown
  decision, an invalid code by `IsCode`, or a negative retry delay.
- `RetainedEnvelope.Outgoing` and `RetainedEnvelope.Incoming` rebuild an envelope from stored
  values through current admission. A `JsonException` or `ArgumentException` means the retained
  values can no longer be admitted and will fail again on every attempt, so a store can
  dead-letter the row under the hold it already has.
- `DeadLetterPageRequest.Admit` validates a dead-letter page query before any database work: a
  page size from 1 through 100, an optional failure code by `IsCode`, and a continuation that
  must come from the same store kind, table, lane and filter. The store reads at most
  `ReadLimit` rows in `(dead_lettered_at, message_id)` order after `After`, and `Page` returns
  the page and its continuation. Continuations are opaque and grant no authority.
- `MessagingStorageRules` admits a store's options before any database work:
  `AdmitDispatchOptions` (positive lease, nonnegative retry delay, nonblank route keys, copied so
  later changes to the caller's collection don't change the selection), `AdmitProcessingOptions`
  (nonnegative retry delay) and `AdmitRetentionBatchSize` (1 through 1000).

## Payload admission

A payload supports at most 64 nested JSON containers and at most 1 MiB (1,048,576 bytes) of
canonical JSON: the UTF-8 length of the text PostgreSQL renders from the stored JSONB value.
Its numbers and strings must also be storable as JSONB: at most 131,072 integer and 16,383
fraction digits per number in positional notation, an exponent within ±1,073,741,822, valid
UTF-8 and no `\u0000` or unpaired surrogate escape. No object may repeat a property name at
any nesting level, because JSONB keeps only the last one and the stored or published payload
would lose the others; names are compared after decoding escapes. Both constructors and
`FromPayload` admit the payload through [Gloaming.Json](../../Gloaming.Json/README.md#admission-rule)
and reject any violation with `JsonException`, before inbox intake or outbox enqueue, even when
producer serializer/parser options allow more. The limits are fixed constants, not options.
Numbers count in full positional notation, so `1e131000` counts as 131,001 bytes; see the
package for the complete counting rule.

Typed and pre-serialized payloads follow the same rule. Raw input whitespace is not counted,
so consumers still bound raw transport bodies and collection sizes.
Transport adapters that parse a body into `IncomingMessage` see the same `JsonException` as
for excess depth, and `ArgumentException` for invalid metadata; classify both as an invalid
envelope before acknowledging. Producer keys, route keys, message names, tenant keys and
correlation and causation IDs are admitted by
[`TextAdmission`](../../Gloaming.Json/README.md#text-admission): each is at most 256 UTF-16
code units with no NUL character or unpaired surrogate, so a peer-supplied header cannot make a
retained row, the producer key in the inbox primary key or a span attribute unbounded. An
admitted envelope's payload and text are storable by the PostgreSQL inbox in a UTF-8 database,
so a remaining intake failure reflects storage, transaction or receipt-conflict state rather
than invalid input. The subscription key is the consumer's configuration and is not admitted.

Inbox intake, outbox enqueue, due-intent staging and contribution registration receive envelopes
constructed, and so admitted, before any SQL runs, and contribution values are admitted when
they are constructed, so the PostgreSQL providers write only admitted payloads. Inbox
processing, outbox dispatch, due-intent release and contribution additions and timeouts admit
an envelope again when they rebuild it from a stored row. That check rejects a row another
writer stored outside the rule, but only after the row has been rendered and read in full, so
it does not bound the read. PostgreSQL
[inbox recovery](../docs/inbox-recovery.md) and [outbox recovery](../docs/outbox-recovery.md)
can stop an unreadable retained row without processing or publishing it.
[Due-intent suppression](../docs/due-intents.md#eligibility-suppression-and-handoff) does not
need a valid envelope. These recovery paths do not relax admission or migrate retained data.

## Observability

See [durable message observability](../docs/observability.md) for optional W3C context and its columns, native
activity/meter names, failure logs and host-owned exporter configuration. Hosts subscribe with
`MessagingInstrumentation.ActivitySourceName` and `MessagingInstrumentation.MeterName`, both
`Gloaming.Messaging`. The core has no logging or OTel dependency.

### Instrumenting a transport or provider

The PostgreSQL, SQL Server and SQLite inbox processors and outbox dispatchers instrument each
attempt through public API, and another provider or transport that dispatches or processes
retained messages can emit the same signals:

```csharp
using var attempt = MessagingInstrumentation.StartDispatch(message);
try
{
    await publisher.PublishAsync(message, cancellationToken);
    attempt.Complete(recorded ? MessagingCompletion.Published : MessagingCompletion.ClaimLost);
}
catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
{
    attempt.Cancel();
    throw;
}
catch (Exception failure)
{
    attempt.Fail(failure);
    throw;
}
```

`StartDispatch(OutgoingMessage)` and `StartProcess(IncomingMessage)` start a
`gloaming.outbox.dispatch` or `gloaming.inbox.process` span under the current activity, linked
to the envelope's retained trace context and tagged with its message, correlation and causation
IDs. When a retained row no longer forms an envelope, `StartDispatch(Guid)` and
`StartProcess(Guid)` carry the message ID only. `Complete` accepts `Published` or `ClaimLost`
for a dispatch and `Processed` for processing; `Cancel` and `Fail` record a cancelled or failed
attempt, and an attempt disposed without an outcome counts as failed. Disposal ends the span
and records the attempt counter and duration histogram, tagged only with `operation` and
`result`, even when no listener samples the span. Keep the attempt on one asynchronous flow,
because its span is the current activity until disposal; it is not thread-safe.

The API records traces and metrics only. Failure logs, retries, failure accounting and where
an attempt begins and ends remain the provider's code; the PostgreSQL, SQL Server and SQLite
operations emit their own optional `ILogger` failure log while the attempt is current.
