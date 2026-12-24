# Transport-independent message envelopes

Transport-independent .NET 11 incoming/outgoing envelopes, `IMessagePublisher`, the
storage-neutral [outbox and inbox role contracts](#role-contracts) with the
[shared sequences](#shared-sequences) the database packages
derive, and their native trace/metric instrumentation. The only package dependency is
[Gloaming.Json](../../Gloaming.Json/README.md) for payload and text admission; logging and
registration use the `ILogger` and dependency injection abstractions in the .NET shared
framework. No EF, hosting, transport, tenancy, actor identity or event-sourcing dependency.

It also holds [durable continuations](../docs/workflows.md): `IWorkflow<TStart,TState>`,
`WorkflowBuilder<TStart,TState>` with the other definition types, and the rules of a turn, which
the three database packages derive.

```csharp
var message = OutgoingMessage.FromPayload(
    Guid.NewGuid(), "exports.render", "exports.render", 1,
    new RenderExportV1(request.Id, request.Pages), jsonOptions);
```

Consumers choose stable delivery IDs, logical RouteKey values, exact durable names/schema
versions, explicit JSON policy and optional opaque TenantKey/CorrelationId/CausationId. IDs must
be nonempty, names/routes nonblank, schema positive and payload defined/non-null. Optional
metadata must be nonblank when supplied. Names, routes, producer keys and optional metadata are
admitted as [text](#payload-admission); constructors reject a violation with `ArgumentException`.
Accepted strings are preserved. The constructor clones JSON; the source JsonDocument may
then be disposed. Both envelopes are sealed classes with get-only properties.

RouteKey is a logical routing key chosen by the producer; the publisher maps it to native
transport targets, and no router or topology manager is supplied. MessageName and SchemaVersion
identify the wire payload contract independently of routing; a CLR class name is not
automatically the wire name. TenantKey is opaque metadata: Messaging does not interpret it,
admit tenants, bind execution context or include it in the outbox primary key.

Typed construction returns a non-generic envelope, so payload types stop at the serialization
boundary. `FromPayload` serializes the value at construction; later changes to the object do not
change queued JSON. It takes the trace context of the current activity unless you pass one
([observability](../docs/observability.md#capture-and-schema)). The caller supplies
JsonSerializerOptions; converters and native type metadata remain consumer choices. Already serialized JSON or Events.Serialization output uses
the constructor.

Implement `IMessagePublisher.PublishAsync(OutgoingMessage,CancellationToken)`. Return only
after the adapter's documented acceptance condition; propagate publication errors and honor
cancellation. A successful return does not mean a receiver's business workflow completed.
Delivery may repeat with the same MessageId. Routes, credentials, transport lifetime and
confirmation policy remain explicit consumer code. No publisher is globally registered.

MessageId identifies one delivery and survives retries. Correlation groups related work;
causation identifies the immediate message/command causing new work. Neither is a replacement
for MessageId or business-operation idempotency, and several legitimate messages can share them.
Optional correlation/causation are retained through storage and publication. A handler's new
reply commonly inherits CorrelationId and uses the incoming MessageId as CausationId; no ambient
metadata runtime supplies this automatically.

IncomingMessage adds ProducerKey, assigned by the receiving adapter after validating its
trusted transport binding. Its payload is cloned before the transport document/buffer is
released. It carries no native delivery tag/channel or physical route. A subscription belongs
to receiver registration, not untrusted payload data. Neither producer/tenant metadata nor
constructing an envelope authenticates a producer or admits a tenant.

`InboxMessageConflictException` has SubscriptionKey/ProducerKey/MessageId properties and no
payload or tenant details in its error text; [inbox intake](../docs/inbox.md#intake-before-acceptance)
states when it is thrown.

`MessageEnvelopeException` says that a received delivery is not a valid envelope, and its `Reason`, a
`MessageEnvelopeFailure`, names the invalid part. The mappings of the
[RabbitMQ](../Gloaming.Messaging.RabbitMQ/README.md#envelope-mapping) and
[Kafka](../Gloaming.Messaging.Kafka/README.md#what-is-refused) packages throw it. Its message carries
no value of the delivery. The inner exception is the parser's own and can quote a fragment, so log the
`Reason` where payloads are sensitive.

## Role contracts

The storage roles are storage-neutral interfaces in the `Gloaming.Messaging` namespace. A storage
package implements them: the [PostgreSQL](../Gloaming.Messaging.Postgres/README.md), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md) packages implement the outbox and inbox roles, and
the PostgreSQL and SQLite packages also implement due intents, contribution sets and
[recurrence](../Gloaming.Messaging.Recurrence/README.md). Each takes a type parameter `TStore`, the
key that names one module's registration. EF consumers use their context type by convention;
Gloaming never resolves the key to a store.

| Role | Operation | Transaction | Contract |
| --- | --- | --- | --- |
| `IOutbox<TStore>` | `EnqueueAsync(transaction, message, ct)` inserts the message at once. | The caller's; the caller commits. | [Outbox](../docs/outbox.md#enqueue) |
| `IOutboxDispatcher<TStore>` | `DispatchNextAsync(connection, ct)` claims, publishes and completes one message. | Its own short transactions on the caller's open connection. | [Outbox](../docs/outbox.md#dispatch) |
| `IInbox<TStore>` | `ReceiveAsync(transaction, subscriptionKey, message, ct)` retains intake. | The caller's (ReadCommitted on PostgreSQL and SQL Server); the caller commits. | [Inbox](../docs/inbox.md#intake-before-acceptance) |
| `IInboxProcessor<TStore>` | `ProcessNextAsync(transaction, subscriptionKey, handler, ct)` processes one delivery. | The caller's (ReadCommitted on PostgreSQL and SQL Server); the caller commits. | [Inbox](../docs/inbox.md#separate-local-processing) |
| `IInboxHandler<TStore>` | `HandleAsync(InboxDelivery, ct)` applies local effects. | The step's transaction, in `InboxDelivery.Transaction`. | [Inbox](../docs/inbox.md#separate-local-processing) |
| `IDueIntents<TStore>` | `StageAsync`, `SuppressAsync`, `SuppressPendingAsync` and `ReleaseAsync` for future messages. | The caller's (ReadCommitted on PostgreSQL, except staging); the caller commits. | [Due intents](../docs/due-intents.md) |
| `IContributionSets<TStore>` | `RegisterAsync`, `AddAsync` and `TimeoutAsync` for one set. | The caller's (ReadCommitted on PostgreSQL, except registration); the caller commits. | [Contribution sets](../docs/contributions.md) |
| `IOutboxDeadLetters<TStore>`, `IInboxDeadLetters<TStore>` | `ListAsync`, `GetAsync` and `RetryAsync`. | The caller's; the caller commits. | [Outbox](../docs/outbox-recovery.md#authorized-inspection-and-retry), [inbox](../docs/inbox-recovery.md#authorized-retry-of-retained-work) recovery |
| `IOutboxFailurePolicy<TStore>`, `IInboxFailurePolicy<TStore>` | `Decide` returns a retry or dead-letter decision. | None. | [Outbox](../docs/outbox-recovery.md#consumer-failure-policy), [inbox](../docs/inbox-recovery.md#consumer-classification-and-stop-policy) recovery |
| `IOutboxConnectionSource<TStore>`, `IInboxTransactionSource<TStore>` | `OpenAsync(ct)` opens one dispatch call's connection; `BeginAsync(ct)` begins one processing step's `IInboxTransaction` (ReadCommitted on PostgreSQL and SQL Server), which `CommitAsync()` commits and disposal rolls back. | The source's connection; the caller commits and disposes the inbox transaction. | [Hosting](../Gloaming.Messaging.Hosting/README.md#select-a-worker) |

The two sources are what the optional Hosting workers resolve for each attempt. The consumer, or
the [EF adapter](../Gloaming.Messaging.EntityFrameworkCore/README.md#hosting-sources) for a
context-backed store, implements them; no storage package does.

Results, options, failures, failure decisions, dead-letter records, pages and queries, the
accounting and completion exceptions, `MessagingFailureCodes` and `OutboxBacklogSnapshot` live
here too.

Every storage operation rejects an ambient `System.Transactions` transaction before any SQL: an
explicit transaction isn't part of the ambient one, so the work would stay committed after the
ambient transaction rolled back. Every statement runs on its transaction's `Connection`, so a
connection that wraps a driver's must be what its transactions return there.
Constructing or registering a PostgreSQL, SQL Server or SQLite store validates only its table
identity and options: no model is inspected, no database is queried, no connection is opened,
no worker starts and no table is created. Enqueue checks the caller's transaction at
operation time; enqueue and dispatch discover database and schema availability through
their actual SQL. DI is optional: nothing is registered unless the consumer calls a registration
method.

Each storage package's registration methods bind one scoped role apiece: an inbox-only module
needs no outbox table or publisher, and dead-letter readers need no producer, worker or handler.
The dispatcher registration resolves the scoped `TPublisher` (registered as scoped unless
already registered), an optional `IOutboxFailurePolicy<TStore>` and a logger; it registers no
global `IMessagePublisher`. The processor registration resolves one optional
`IInboxFailurePolicy<TStore>` for every subscription of the store and a logger; the processor
calls the policy after a handler or completion failure and successful rollback to the
savepoint. Each registration method is called once per store, and a workflow's once per start
input and state: a second call throws `InvalidOperationException` that names those types and adds
nothing, whether or not its arguments differ. Invalid table names and options throw at
registration.

This package provides the registration methods for the consumer's handlers and failure
policies, so a module that owns one references no worker package:

```csharp
using Gloaming.Messaging;

services.AddInboxHandler<RenderDbContext, RenderExportHandler>("rendering.jobs");
services.AddInboxFailurePolicy<RenderDbContext, RenderInboxFailurePolicy>();
services.AddOutboxFailurePolicy<ExportDbContext, ExportFailurePolicy>();
```

Each registers one scoped service: the handler under its subscription key with native keyed DI,
each policy once for its store. A second policy for the same store, or a second handler for the
same store and subscription, throws `InvalidOperationException`. The optional
[hosting package](../Gloaming.Messaging.Hosting/README.md) supplies the workers that resolve
the handler; a consumer's own loop resolves it from each attempt's scope with
`GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey)`.

### Logging a thrown failure

`DispatchNextAsync` and `ProcessNextAsync` log a failure they return as `FailureRecorded`, or as
`ClaimLost` after a failed publication. They log nothing they throw: the
[hosted workers](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract) do, and a
caller with its own loop logs each exception itself, with the `MessageId` of
`OutboxFailureAccountingException`, `OutboxCompletionException` or
`InboxFailureAccountingException`. Log it before disposing the transaction of a processing step,
whose disposal can throw and replace it.

One rule keeps Gloaming's own reading of a stored value out of the log: when
`RetainedEnvelopeUnreadable` of an accounting exception is true, log the identity, the type of the
inner exception and `AccountingFailure`, not the inner exception's text, which `ToString` includes.
The retained envelope no longer rebuilds, and the parsing error can quote it. When it is false, the
inner exception is what publication or processing threw, and can quote whatever your publisher or
handler, or the database driver, put in it. So can an exception of your own that wraps an accounting
exception: the property is not on the wrapper.

### Shared sequences

The sequences that are the same on every database live here once, in abstract bases that the
database packages derive. Consumers construct and register the sealed database classes
(`PostgresOutboxDispatcher<TStore>`, `SqliteInboxProcessor<TStore>` and so on) and call them
through the role interfaces; they never call a step.

- `OutboxDispatcher<TStore>` admits the options, then for each `DispatchNextAsync` claims one
  row, rebuilds its envelope through current admission, publishes within three quarters of the
  lease, and completes the row or takes the failure decision and records it under the claim's
  lease token. It begins and commits each short transaction, dead-letters a row whose envelope
  no longer rebuilds, wraps unconfirmed outcomes in the accounting and completion exceptions,
  instruments the attempt and logs each failure it returns as a result.
- `InboxProcessor<TStore>` admits the retry delay, then for each `ProcessNextAsync` locks one
  delivery in the caller's transaction, rebuilds its envelope, sets a savepoint, runs the
  handler and completes the delivery, or rolls back to the savepoint, takes the failure decision
  and records it. It too dead-letters an unreadable row, wraps unconfirmed accounting,
  instruments the attempt and logs each failure it returns as a result.
- `DueIntents<TStore>` admits keys, instants, batch sizes and the payload budget and decides a
  suppression from the locked state. Release is one step: the database selects, copies and marks a
  batch.
- `ContributionSets<TStore>` locks a set and rebuilds its definition. Adding compares a repeated
  contribution with the stored one and counts the rest. The base enqueues the notice and suppresses
  the signal when the set closes.
- `RecurringIntents<TStore>` compares a generation with the calendar and policy it is planned with,
  plans from the locked progress and stages the occurrences through `IDueIntents<TStore>`.

Each protected step is one database's statements, such as claiming a message or locking a set. The
`Retained…` records carry stored rows between a step and its base, with JSON columns as text;
`AccountedFailure` carries the decision a failure is recorded with. The bases are not
a supported extension point: only Gloaming's database packages derive them, and their steps may
change in any release together with those packages
([ADR 0050](../../../docs/adr/0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface)).

### Shared storage rules

These public rules serve the bases, the registrations and storage package authors; each storage
package keeps its own SQL, locking and fences, and the rules never call back into storage.

- `StorageTable(schema, name)` is the schema-qualified identity of one outbox or inbox table. It
  rejects a null or blank name or one containing NUL with `ArgumentException` and keeps both
  names exactly as given; each database package quotes them with its own rule and may reject
  names its database cannot hold.
- `MessagingStorageRules.AdmitKey` admits a route, subscription or producer key: nonblank
  text that `TextAdmission` admits (at most 256 UTF-16 code units, no NUL, no unpaired
  surrogate) and that doesn't end in a space, which SQL Server's `=` ignores. Every store applies
  it to every key it is given, before any SQL, and the envelopes apply it to their route and
  producer keys, so a key names the same lane on every database. A refusal is an
  `ArgumentException` naming the parameter.
- `MessagingFailureRules.AdmitCode` admits a failure code by the same text rule with at most
  `MaximumCodeLength` (128) UTF-16 code units, and `AdmitsRetryDelay` checks that a delay is
  nonnegative. The bases apply both to a policy's decision before a store records it; a null
  or unknown decision, an invalid code or a negative retry delay is an `InvalidOperationException`
  that fails the accounting, so it surfaces as the `AccountingFailure` of
  `OutboxFailureAccountingException` or `InboxFailureAccountingException`.
- `DeadLetterPageRequest.Admit` validates a dead-letter page query and its continuation before
  any database work, against the
  [dead-letter query contract](../docs/outbox-recovery.md#dead-letter-queries). The store reads
  at most `ReadLimit` rows strictly after the `After` position (a `DeadLetterPosition`) in that
  order, and `Page` returns them as a `DeadLetterPage<TItem>` with its continuation, reading the
  last item's position through `IDeadLetter`, which `InboxDeadLetter` and `OutboxDeadLetter`
  implement. Each storage package keeps its own paging SQL.
- `MessagingStorageRules` admits a store's options before any database work:
  `AdmitDispatchOptions` (positive lease, nonnegative retry delay, and route keys that are null
  or a nonempty collection of keys `AdmitKey` admits, copied so later changes to the caller's
  collection can't retarget a live dispatcher) and `AdmitRetentionBatchSize` (1 through 1000).
  Invalid options throw `ArgumentOutOfRangeException`, and an invalid route selection
  `ArgumentException`. The dispatcher base applies the first when it is constructed, and each
  registration applies it too. An inbox processor and its registration refuse a negative
  `retryDelay` with `ArgumentOutOfRangeException`.
- `MessagingStorageRules.AdmitRegistration<TService>` refuses a service that the collection already
  holds, with `InvalidOperationException`. Every registration method applies it.

### Failure codes

Failure policies and dead-letter code filters use codes that pass
`MessagingFailureRules.AdmitCode`, which every supported database stores and compares as
written. Use a safe, fixed vocabulary, never exception text, payload or credentials.

## Payload admission

Both constructors and `FromPayload` admit the payload through the
[Gloaming.Json admission rule](../../Gloaming.Json/README.md#admission-rule), which bounds depth,
JSONB storability and how much longer a number renders than its JSON text
([ADR 0034](../../../docs/adr/0034-durable-json-admission.md)),
and reject any violation with `JsonException`, before inbox intake or outbox enqueue, even when
producer serializer/parser options allow more. These limits are fixed constants, not options.

Construction doesn't bound the payload's size; the store that writes it does. Every outbox and
inbox store refuses, with `JsonException` and before any SQL, a payload whose JSON text is
longer than its budget in UTF-8 bytes, counted as given, whitespace and escapes included
([size budget](../../Gloaming.Json/README.md#size-budget)). The budget is the
`maximumPayloadBytes` argument of the store's constructor and registration, 1 MiB unless set:

```csharp
services.AddPostgresInbox<OrdersDbContext>(inboxTable, maximumPayloadBytes: 256 * 1024);
```

Typed and pre-serialized payloads follow the same rules. Transport adapters that parse a body
into `IncomingMessage` see the same `JsonException` as for excess depth, and `ArgumentException`
for invalid metadata; classify both as an invalid envelope before acknowledging. Inbox intake
throws that `JsonException` for a payload beyond the store's budget before it touches the
transaction; classify it the same way. Producer keys, route keys, message names, tenant keys and
correlation and causation IDs are admitted by
[`TextAdmission`](../../Gloaming.Json/README.md#text-admission): each is at most 256 UTF-16
code units with no NUL character or unpaired surrogate, so a peer-supplied header cannot make a
retained row, the producer key in the inbox primary key or a span attribute unbounded. The route
and producer keys also refuse a trailing space ([shared storage rules](#shared-storage-rules)). On every supported
database (PostgreSQL in a UTF-8 database), an admitted envelope's intake therefore fails only for
storage, transaction or receipt-conflict reasons.
The subscription key is the consumer's configuration; each store admits it with
`MessagingStorageRules.AdmitKey`, not envelope admission.

### Payload size across a hop

SQL Server and SQLite stores keep the payload text without its insignificant whitespace (SQL
Server with [`JsonText.Compact`](../../Gloaming.Json/README.md#compact-text), SQLite with
`json()`), its strings as written, and hand it on as stored. PostgreSQL stores JSONB, which
renders a space after every `,` and `:` and every number in positional form.
The PostgreSQL outbox dispatcher, before the publisher receives the envelope, and the inbox
processor, before the handler does, remove that whitespace with
[`JsonText.Compact`](../../Gloaming.Json/README.md#compact-text). A payload without
exponent numbers is therefore handed on no longer than its store measured it, and a receiving
inbox with the same budget accepts it. Each number written with an exponent, however, arrives up
to 320 characters longer ([number expansion](../../Gloaming.Json/README.md#admission-rule)), so a
receiver with the same budget can refuse such a payload after the producer committed. Give a
receiving inbox fed by a PostgreSQL outbox a budget that allows for that expansion, or lower the
producer's budget, and keep the transport's own record limit above both. In the worst case, an
array of short exponents such as `1e324`, PostgreSQL renders a payload about 55 times as long, so a
store budget above about 18 MiB can admit a row whose rendering passes PostgreSQL's 1 GB text limit
and fails every read.

Inbox intake, outbox enqueue, due-intent staging and contribution registration receive envelopes
constructed, and so admitted, before any SQL runs, and contribution values are admitted when
they are constructed, so the storage packages write only admitted payloads. Each store also checks
the payload's size against its budget before any SQL. Due-intent release copies the stored columns
into the outbox inside the database, so nothing is rebuilt or measured again. A contribution set's
notice is rebuilt from its stored envelope, without the whitespace PostgreSQL's rendering adds, and
enqueued; an outbox that refuses its size fails that call.

Inbox processing, outbox dispatch and contribution operations admit an envelope again when they
rebuild it from a stored row, without the size check. That readback admission
rejects a row another writer stored outside the rule, but only after the row has been rendered
and read in full, so it does not bound the read. [Inbox recovery](../docs/inbox-recovery.md) and
[outbox recovery](../docs/outbox-recovery.md) stop an unreadable retained row without processing
or publishing it. These recovery paths do not relax admission or migrate retained data.

## Instrumentation

[Durable message observability](../docs/observability.md) states the signals, their names and
host wiring. `OutboxDispatcher<TStore>` and `InboxProcessor<TStore>` instrument each attempt, so
the PostgreSQL, SQL Server and SQLite packages emit the same signals. Each attempt has a
`gloaming.messaging.outbox.dispatch` or `gloaming.messaging.inbox.process` span under the current
activity, linked to the envelope's retained trace context. The span carries the message,
correlation and causation IDs as `messaging.message.id`, `messaging.message.conversation_id` and
`gloaming.messaging.causation_id`, or the message ID only when a retained row no longer forms an
envelope. The counter `gloaming.messaging.attempts` and the histogram
`gloaming.messaging.attempt.duration` count each attempt even when no listener samples the span.
Their only tags are `messaging.operation.name` and `gloaming.messaging.result`, which the span
carries too. Hosts subscribe to `MessagingInstrumentation.ActivitySourceName` and
`MessagingInstrumentation.MeterName`; the attempt API itself is internal to this package.
