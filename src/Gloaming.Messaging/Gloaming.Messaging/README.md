# Gloaming.Messaging

The contracts of Gloaming's durable messaging, for every database and transport: the message envelopes,
`IMessagePublisher`, the outbox, inbox, due-intent, contribution and recurrence roles, durable workflows,
and the traces and metrics of dispatch and processing.

## When to use it

- You write a publisher, an inbox handler, a failure policy or a workflow. A project that holds only those
  needs no storage or worker package.
- Your module sends or receives messages. Then add the storage package of its database, which implements the
  [roles](#role-contracts) and brings this package.

## Install

```bash
dotnet add package Gloaming.Messaging
```

It brings `Gloaming.AdoNet` and `Gloaming.Json`, and no database driver, EF Core, transport or workers.
Logging and dependency injection come from the .NET shared framework.

## Example

A message, and a publisher that hands it to your transport:

```csharp
using System.Text.Json;
using Gloaming.Messaging;

var message = OutgoingMessage.FromPayload(
    messageId: Guid.NewGuid(),
    routeKey: "exports.render",
    messageName: "exports.render",
    schemaVersion: 1,
    payload: new RenderExportV1(requestId, pages),
    serializerOptions: JsonSerializerOptions.Web);

public sealed record RenderExportV1(Guid RequestId, int Pages);

public sealed class ExportPublisher(ExportTransport transport) : IMessagePublisher
{
    // Return only after the transport has accepted the message; let its exceptions through.
    public Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken) =>
        transport.SendAsync(message.RouteKey, message.MessageId, message.Payload, cancellationToken);
}
```

`ExportTransport` stands for your own client. The [outbox](../docs/outbox.md) stores the message with your
business change and calls the publisher later.

## Guides

- [The guides of the family](../README.md#guides): outbox, inbox, recovery, retention, scheduling, workflows
  and observability.
- [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md): workers that poll the outbox, the
  inbox, the due intents and the recurring intents, and that delete finished rows by age.
- [Gloaming.Messaging.RabbitMQ](../Gloaming.Messaging.RabbitMQ/README.md) and
  [Gloaming.Messaging.Kafka](../Gloaming.Messaging.Kafka/README.md): the envelope on each transport.

## Envelopes

`OutgoingMessage` is what a producer enqueues and a publisher receives. `IncomingMessage` is what a
receiving adapter builds and a handler receives. Both are sealed, have get-only properties and copy the
payload, so the source `JsonDocument` can be disposed.

| Property | Meaning |
| --- | --- |
| `MessageId` | Identifies one delivery and stays the same on every retry. Not empty. |
| `RouteKey` (outgoing) | The producer's logical route. Your publisher maps it to an exchange, topic or endpoint. |
| `ProducerKey` (incoming) | The producer, assigned by the receiving adapter from a transport binding it trusts, never from the payload. |
| `MessageName`, `SchemaVersion` | The payload's contract, independent of the route and of any CLR type name. The version is positive. |
| `Payload` | JSON, neither null nor undefined. |
| `TenantKey` | Optional. Messaging doesn't interpret it: it admits no tenant and grants no access. |
| `CorrelationId` | Optional. Groups related messages. |
| `CausationId` | Optional. What caused this message, usually the `MessageId` of the one being handled. |
| `TraceParent`, `TraceState` | Optional W3C trace context ([rules](../docs/observability.md#capture-and-schema)). |

The constructor takes JSON you already have. `FromPayload` serializes a value at once with the options you
pass, so a later change of the object doesn't change the message, and takes the trace context of the current
activity unless you pass one. Nothing copies the correlation of a handled message to a reply: pass it
yourself. Several messages can share a correlation or causation ID, so neither replaces the message ID or an
idempotent business operation.

An invalid message ID, version, key or other text throws `ArgumentException`, or a type derived from it; a
payload outside the [admission rule](#payload-admission) throws `JsonException`.

`PublishAsync` returns only when the transport has accepted the message, throws when it hasn't, and honours
its token. Its return doesn't say that a receiver has processed the message. The same message can be
published more than once, with the same `MessageId`.

`InboxMessageConflictException` names the subscription, the producer and the message ID, and no payload or
tenant; [inbox intake](../docs/inbox.md#intake-before-acceptance) states when it is thrown.

`MessageEnvelopeException` says that a received delivery is not a valid envelope, and its `Reason`, a
`MessageEnvelopeFailure`, names the invalid part. The mappings of the
[RabbitMQ](../Gloaming.Messaging.RabbitMQ/README.md#envelope-mapping) and
[Kafka](../Gloaming.Messaging.Kafka/README.md#what-is-refused) packages throw it. A mapping for another
transport passes the body and the values it read to `IncomingEnvelope.Read`, in the
`Gloaming.Messaging.TransportAuthoring` namespace, so that it refuses them with the same reasons, and
it decodes a header's text with `IncomingEnvelope.DecodeText`. For the message that it writes,
`OutgoingEnvelope` gives the trace context. The exception's message carries no value of the delivery.
The inner exception is the parser's own and can quote a fragment, so log the `Reason` where payloads are
sensitive.

## Role contracts

The [PostgreSQL](../Gloaming.Messaging.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md) packages implement every storage role below and
[workflows](../docs/workflows.md). `TStore` is a key that names one module's registration, by
convention the EF context type or a marker class; Gloaming never resolves it.

| Role | Operation | Runs on | Contract |
| --- | --- | --- | --- |
| `IOutbox<TStore>` | `EnqueueAsync` inserts a message; `Admit` only checks its size. | Your transaction; `Admit` uses none. | [Outbox](../docs/outbox.md#enqueue) |
| `IOutboxDispatcher<TStore>` | `DispatchAsync` claims, publishes and completes up to as many messages as you ask for. | Your open connection, in its own short transactions. | [Outbox](../docs/outbox.md#dispatch) |
| `IInbox<TStore>` | `ReceiveAsync` stores a delivery. | Your transaction. | [Inbox](../docs/inbox.md#intake-before-acceptance) |
| `IInboxProcessor<TStore>` | `ProcessAsync` processes up to as many deliveries as you ask for. | Your transaction. | [Inbox](../docs/inbox.md#separate-local-processing) |
| `IInboxHandler<TStore>` | `HandleAsync` applies local effects. | The step's transaction, in `InboxDelivery.Transaction`. | [Inbox](../docs/inbox.md#separate-local-processing) |
| `IDueIntents<TStore>` | `StageAsync`, `SuppressAsync`, `SuppressPendingAsync` and `ReleaseAsync` for future messages. | Your transaction. | [Due intents](../docs/due-intents.md) |
| `IContributionSets<TStore>` | `RegisterAsync`, `AddAsync` and `TimeoutAsync` for one set. | Your transaction. | [Contribution sets](../docs/contributions.md) |
| `IRecurringIntents<TStore>` | `RegisterAsync`, `PlanAsync` and `StopAsync` for a recurring schedule. | Your transaction. | [Recurrence](../docs/recurrence.md) |
| `IOutboxDeadLetters<TStore>`, `IInboxDeadLetters<TStore>` | `ListAsync`, `GetAsync`, `RedriveAsync` and `DiscardAsync`. | Your transaction. | [Outbox](../docs/outbox-recovery.md#authorized-inspection-and-redrive) and [inbox](../docs/inbox-recovery.md#authorized-redrive-of-retained-work) recovery |
| `IOutboxBacklog<TStore>`, `IInboxBacklog<TStore>`, `IDueIntentBacklog<TStore>` | `ReadBacklogAsync` counts unfinished work: of one route, or of every subscription or scope. | Your transaction. | [Outbox](../docs/outbox-observability.md), [inbox](../docs/inbox-observability.md) and [due-intent](../docs/due-intents.md#backlog) backlog |
| `IOutboxRetention<TStore>`, `IInboxRetention<TStore>`, `IDueIntentRetention<TStore>`, `IWorkflowRetention<TStore>` | `DeleteDispatchedBatchAsync`, `DeleteProcessedBatchAsync`, `DeleteClosedBatchAsync` and `DeleteCompletedBatchAsync` delete one batch of old work. | Your transaction. | [Outbox](../docs/outbox-retention.md), [inbox](../docs/inbox-retention.md), [due-intent](../docs/due-intents.md#retention) and [workflow](../docs/workflows.md#retention) retention |
| `IOutboxFailurePolicy<TStore>`, `IInboxFailurePolicy<TStore>` | `Decide` chooses a retry or a dead letter. | No transaction. | [Outbox](../docs/outbox-recovery.md#consumer-failure-policy) and [inbox](../docs/inbox-recovery.md#consumer-classification-and-stop-policy) recovery |
| `IOutboxConnectionSource<TStore>`, `IInboxTransactionSource<TStore>` | Open what one attempt of a hosted worker runs on. | | [Hosting](../Gloaming.Messaging.Hosting/README.md#select-a-worker) |
| `IDueIntentScopeSource<TStore>` | `ListScopesAsync` names the scopes that the hosted due-intent worker releases. | No transaction. | [Hosting](../Gloaming.Messaging.Hosting/README.md#release-due-intents) |
| `IRecurringGenerationSource<TStore>` | `ListGenerationsAsync` names the generations that the hosted recurring-intent worker plans, with their calendars and envelope factories. | No transaction. | [Hosting](../Gloaming.Messaging.Hosting/README.md#plan-recurring-intents) |
| `IOutboxRetentionSource<TStore>`, `IInboxRetentionSource<TStore>`, `IDueIntentRetentionSource<TStore>` | `ListRoutesAsync`, `ListLanesAsync` and `ListScopesAsync` name what the hosted retention workers delete from, each entry with its period. | No transaction. | [Hosting](../Gloaming.Messaging.Hosting/README.md#delete-finished-rows) |
| `IInboxTransactionJoin<TStore>` | `JoinAsync` lets the scope of one delivery work in the step's transaction. | The step's transaction, in `InboxDelivery.Transaction`. | [Hosting](../Gloaming.Messaging.Hosting/README.md#process-several-deliveries-in-one-step) |

Where the transaction is yours, you commit it. Some operations refuse an isolation level; the storage
package lists them for [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions).

Every storage operation refuses an ambient `System.Transactions` transaction with
`InvalidOperationException` before any SQL: your explicit transaction isn't part of the ambient one, so its
work would stay committed after the ambient transaction rolled back. Every statement runs on its
transaction's `Connection`, so a connection that wraps a driver's must be what its transactions return
there.

You implement the connection and the transaction source of the hosted workers and the join, or the [EF
adapter](../Gloaming.Messaging.EntityFrameworkCore/README.md#hosting-sources) does for a store with a context.
No storage package does. The sources of scopes, generations and retention periods are yours too, or the fixed
lists of `AddDueIntentScopes`, `AddRecurringGenerations`, `AddOutboxRetentionRoutes`, `AddInboxRetentionLanes`
and `AddDueIntentRetentionScopes`.

### Registration

Dependency injection is optional: every store has a public constructor. Constructing or registering one
checks only its table names and options. It opens no connection, creates no table and starts no worker, so a
missing table shows at the first operation.

Each registration method of a storage package adds one scoped role, so a module with only an inbox needs no
outbox table and no publisher. These roles resolve other services with them:

| Role | Needs | Uses, if registered |
| --- | --- | --- |
| Dispatcher | The publisher type you name. The method registers it as scoped if it is missing, but not as `IMessagePublisher` | `IOutboxFailurePolicy<TStore>`, a logger, and the `TimeProvider` that times the publication |
| Inbox processor | | `IInboxFailurePolicy<TStore>`, for every subscription of the store, and a logger |
| Contribution sets | `IOutbox<TStore>` and `IDueIntents<TStore>` | |
| Recurring intents | `IDueIntents<TStore>` | |
| Workflow | `IOutbox<TStore>` | |

Register what a role needs as well. A missing service shows only when the role is resolved, which then
throws `InvalidOperationException`.

A role is registered once per store, and a workflow once per start input and state. A second call throws
`InvalidOperationException`, whether or not its arguments differ.

The outbox, its dispatcher, dead letters, backlog read and retention, and the due intents, which release into
the outbox, name one outbox table for one store, in whatever order you register them. So do the inbox, its
processor, dead letters, backlog read and retention with one inbox table, and the due intents, their backlog
read and their retention with one due-intent table. A different table throws
`InvalidOperationException` with the store key and both tables, because messages would be stored in a table
that nothing reads, or counted in one that nothing writes. To use a second table on purpose, for example to drain an old one, register its roles
under a second store key. Only registrations in one service collection are compared, so give every host of a
module the same tables. A store can have several workflow tables, so the table of its workflow retention is
compared with none of them. Register the roles of one store from one storage package, because each package
compares names by the rule of its own database.

This package registers your own handlers and policies, each as scoped, and fixed lists of due-intent scopes
and recurring generations:

```csharp
using Gloaming.Messaging;

services.AddInboxHandler<RenderDbContext, RenderExportHandler>("rendering.jobs");
services.AddInboxFailurePolicy<RenderDbContext, RenderInboxFailurePolicy>();
services.AddOutboxFailurePolicy<ExportDbContext, ExportFailurePolicy>();
services.AddDueIntentScopes<ExportDbContext>(["export.reminders"]);
services.AddRecurringGenerations<ExportDbContext>([nightlyExport]); // a RecurringGeneration
services.AddOutboxRetentionRoutes<ExportDbContext>([new("exports.render", TimeSpan.FromDays(14))]);
```

A handler is a keyed service under its subscription key. A second policy, or a second list of one
kind, for a store, or a second handler for a store and subscription, throws
`InvalidOperationException`. The [hosted worker](../Gloaming.Messaging.Hosting/README.md) resolves the
handler; your own loop does it from each attempt's scope with
`GetRequiredKeyedService<IInboxHandler<TStore>>(subscriptionKey)`.

### Logging a thrown failure

`ProcessAsync` logs each delivery whose failure it counts in `FailuresRecorded`. `DispatchAsync` logs each
message whose failure it counts in `FailuresRecorded`, or in `ClaimsLost` after a failed publication or an
unreadable row.
They log nothing they throw: the [hosted
workers](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract) do, and a caller with its
own loop logs each exception itself, with the `MessageId` of `InboxFailureAccountingException`, or the
`MessageIds` of `OutboxClaimNotConfirmedException` joined into one text, because a structured log can write
a list as the name of its type. The text of `OutboxOutcomeNotConfirmedException` names each affected message
with its errors. Log the exception before disposing the transaction of a processing step, whose disposal can
throw and replace it.

One rule keeps Gloaming's own reading of a stored value out of the log: when `RetainedEnvelopeUnreadable` of
an accounting exception is true, log the identity, the type of the inner exception and `AccountingFailure`,
not the inner exception's text, which `ToString` includes. The text of `OutboxOutcomeNotConfirmedException`
already leaves it out. The stored row no longer forms an envelope, and
the parsing error can quote it. When it is false, the inner exception is what publication or processing
threw, and can quote whatever your publisher or handler, or the database driver, put in it. So can an
exception of your own that wraps an accounting exception: the property is not on the wrapper.

### Shared sequences

The sequences that are the same on every database are abstract bases in this package:
`OutboxDispatcher`, `InboxProcessor`, `DueIntents`, `ContributionSets`, `RecurringIntents` and
`Workflow`. Each protected step is one database's statements, and the `Retained…` records carry
stored rows between a step and its base. These types, and the other types that only a storage
package uses, such as `DeadLetterPageRequest` and `DueIntentState`, are in the
`Gloaming.Messaging.StorageAuthoring` namespace. You construct or register the sealed classes of a
database package, such as `PostgresOutboxDispatcher<TStore>`, and never call a step.

The bases are not a supported extension point: only Gloaming's database packages derive them, and their
steps can change in any release together with those packages ([ADR
0050](../../../docs/adr/0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface)).

### Shared storage rules

The same rules apply on every database, before any SQL:

| What | Rule | A refusal throws |
| --- | --- | --- |
| A route, subscription, producer or scope key (`MessagingStorageRules.AdmitKey`) | Not blank, at most 256 UTF-16 code units, no unpaired surrogate, no character below U+0020 (NUL, tab and line breaks among them), no trailing space. SQL Server compares text of different length as if spaces followed the shorter one. The last two rules keep two keys from being equal there, and make ordinal order the order of its keys. | `ArgumentException` |
| `StorageTable(schema, name)`, which names one Messaging table | Neither name blank or containing NUL. Each database package quotes the names as given and can refuse more. | `ArgumentException` |
| `OutboxDispatchOptions` | A positive lease of at most 30 days (`MessagingStorageRules.MaxLeaseDuration`) and a nonnegative retry delay. | `ArgumentOutOfRangeException` |
| `new OutboxRoutes.Only(keys)`, a dispatcher's route selection | At least one key, each valid. The keys are copied, so changing your collection later has no effect. | `ArgumentException` |
| An inbox processor's retry delay | Not negative. | `ArgumentOutOfRangeException` |
| The batch size of a dispatch | From 1 through 1000 messages. | `ArgumentOutOfRangeException` |
| The batch size of a processing step | From 1 through 100 deliveries. | `ArgumentOutOfRangeException` |
| A retention batch | From 1 through 1000 rows. | `ArgumentOutOfRangeException` |
| A dead-letter page | From 1 through 100 items, a valid code and a continuation of the same query ([queries](../docs/outbox-recovery.md#dead-letter-queries)). | `ArgumentOutOfRangeException` for the size, otherwise `ArgumentException` |

### Failure codes

A failure policy returns a code with its decision, and a dead-letter query can filter on one. A code is not
blank, has at most 128 UTF-16 code units, and holds no NUL, unpaired surrogate or trailing space
(`MessagingFailureRules.AdmitCode`). Use a small fixed vocabulary, never exception text, payload or
credentials. `MessagingFailureCodes` holds the codes that Gloaming records itself: `processing-failed` and
`publication-failed` without a policy, and `materialization-failed` for a stored row that no longer forms an
envelope.

A policy that throws, or returns null, a negative delay or an invalid code, fails the accounting. The reason is
in the `AccountingFailure` of the `InboxFailureAccountingException` that a processing step throws, or of the
`OutboxFailureAccountingException` that a dispatch throws inside `OutboxOutcomeNotConfirmedException`.

## Payload admission

Constructing either envelope applies the [admission rule of
Gloaming.Json](../../Gloaming.Json/README.md#admission-rule) to the payload, whatever your serializer
options allow, and throws `JsonException` for a value outside it. The producer key, route key, message name,
tenant key and correlation and causation IDs pass [text
admission](../../Gloaming.Json/README.md#text-admission): at most 256 UTF-16 code units, no NUL and no
unpaired surrogate. The route and producer keys also refuse a trailing space and a character below
U+0020.

The size is the store's check, not the envelope's. Every outbox, inbox, due-intent and contribution store
refuses, with `JsonException` and before any SQL, a payload longer than its budget, 1 MiB unless you set
`maxPayloadBytes` ([how it is counted](../../Gloaming.Json/README.md#size-budget)):

```csharp
services.AddPostgresInbox<OrdersDbContext>(inboxTable, maxPayloadBytes: 256 * 1024);
```

An adapter that builds an `IncomingMessage` itself treats the `JsonException` and `ArgumentException` of the
constructor, and the `JsonException` of intake, as an invalid delivery, and decides on it before it
acknowledges.

Dispatch, processing and contribution operations apply the rule again when they rebuild an envelope from a
stored row, but not the size check. By then the row has been read in full, so this doesn't bound the read.
Dispatch and processing dead-letter a row that no longer passes ([outbox](../docs/outbox-recovery.md) and
[inbox](../docs/inbox-recovery.md) recovery). Releasing a due intent copies the stored columns inside the
database and checks nothing again.

### Payload size across a hop

A payload can be longer when it arrives than when its producer measured it, only on PostgreSQL and only when
it holds numbers written with an exponent ([why, and by how
much](../../Gloaming.Json/README.md#a-value-can-read-back-longer)). A receiving inbox with the same budget
can then refuse a message that its producer has already committed. Give an inbox that is fed by a PostgreSQL
outbox a larger budget than the producer's, or give the producer a smaller one, and keep the transport's own
record limit above both. On PostgreSQL a budget above about 18 MiB can even admit a payload that nobody can
read again.

## Instrumentation

Every attempt to dispatch or process a message is counted, and has a span when a listener samples it, the
same on each database. A host subscribes to `MessagingInstrumentation.ActivitySourceName` and
`MessagingInstrumentation.MeterName`. A dispatch that asks for more than one message
adds a span around its attempts and a measurement of how many it claimed. A processing step that asks for
more than one delivery does the same with how many it locked.
[Observability](../docs/observability.md) lists the names, tags and results.
