# Durable inbox setup and contract

Worker registration and polling options are supplied by the explicitly selected
[hosting package](../Gloaming.Messaging.Hosting/README.md), using the
`Gloaming.Messaging.Hosting` namespace. Callable persistence/delivery
operations remain independently usable without this package.

Retain incoming delivery before acknowledging its transport, then process it separately.
Inbox-only use needs neither an outbox table/publisher nor event sourcing or context libraries.
PostgreSQL through [Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md), from EF
or plain ADO.NET, SQL Server through
[Gloaming.Messaging.SqlServer](../Gloaming.Messaging.SqlServer/README.md) and SQLite through
[Gloaming.Messaging.Sqlite](../Gloaming.Messaging.Sqlite/README.md) are the supported storage.
This page describes the PostgreSQL package. The SQL Server and SQLite packages register the same
roles (`AddSqlServerInbox` and `AddSqlServerInboxProcessor`, `AddSqliteInbox` and
`AddSqliteInboxProcessor`), and each README states where it differs. On SQLite there is one
writer at a time, so a processing step blocks every other writer while its handler runs, and
intake compares minified JSON text rather than JSONB.

## Explicit composition

Import `Gloaming.Messaging.Postgres`. The module's migration creates the inbox from
`PostgresMessagingSchema.CreateInboxTableSql(RenderDbContext.Inbox)` without requiring an EF mapping.
The sample's `RenderDbContext.Inbox` is `new StorageTable("rendering", "incoming_work")`.

```csharp
// Native context registration/provider/migrations remain consumer source.
services.AddPostgresInbox<RenderDbContext>(RenderDbContext.Inbox); // Intake only is independently usable.
services.AddInboxHandler<RenderDbContext, RenderExportHandler>("rendering.jobs");
services.AddPostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, new InboxProcessingOptions(TimeSpan.FromSeconds(1)));

// Optional, after processor/handler and native logging.
services.AddInboxWorker<RenderDbContext>("rendering.jobs",
    new WorkerPollingOptions(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)),
    EfMessaging.ProcessInTransactionAsync<RenderDbContext>);
```

No marker/base DbContext, context discovery, automatic migrations, transport wiring or global
handler registry. All services are keyed by the owning store type, here the context; handler
bindings additionally use native keyed DI by subscription. Duplicate handler registration is a
configuration error, and so is a second processor registration for the same store.
`AddInboxHandler` and the worker come from the hosting package. Each store binds one inbox
table, created from the package's [DDL](../Gloaming.Messaging.Postgres/README.md#tables).
Intake, processing and recovery read and write the table with SQL on the caller's transaction;
no EF model, query filter or save guard is involved. Privileged SQL and bulk writes are outside
this contract.

Subscriptions are processing lanes within that table, not separate tables or necessarily separate
producers. Each context/subscription selects one handler, which can decode multiple configured
message contracts/producers. Transport adapters choose the subscription explicitly; Gloaming does
not route subscriptions from queue names or payload types.

## Intake before acceptance

The adapter validates trusted producer binding, named schema/payload and any required tenant
admission before retaining work. ProducerKey is an assigned namespace, not proof of authentication.
TenantKey does not grant access. Core construction validates technical shape and owns a payload
clone; the adapter/handler chooses exact decoding and business compatibility.

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(
    IsolationLevel.ReadCommitted, cancellationToken);
InboxReceiveResult result = await inbox.ReceiveAsync(
    transaction.GetDbTransaction(), "rendering.jobs", admittedMessage, cancellationToken);
await transaction.CommitAsync(cancellationToken);
// Only now acknowledge the broker, or return successful HTTP acceptance.
```

ReceiveAsync executes parameterized native SQL immediately on the caller's transaction, not a
tracked Add requiring a later SaveChanges. It neither saves business changes nor commits. If
intake includes other tracked local changes, the caller explicitly saves those before commit.
Both Queued and AlreadyReceived are provisional until that transaction commits. An ambient
transaction and other isolation levels are rejected in this capability.

The primary key is (SubscriptionKey, ProducerKey, MessageId). Subscription is a stable receiving
registration, selected from trusted configuration rather than the wire body. Multiple subscriptions
can independently retain a fan-out delivery; producer namespaces are independent. Renaming either
key changes deduplication/dispatch meaning and needs deliberate migration.

AlreadyReceived compares a retained row whether pending or processed. Equal MessageName,
SchemaVersion, JSONB Payload, TenantKey, CorrelationId and CausationId are required. JSONB
object-property order/whitespace/equal numeric spellings compare as equivalent; array order
and changed values do not. Changed tenant metadata under the same key is a conflict, not a new
delivery. InboxMessageConflictException carries the conflicting key without payload/tenant
details in its error text. Transport code must not treat that conflict as accepted duplication.

The insert handles a competing unique key, then a separate ReadCommitted statement observes
the committed winner. A rolled-back winner permits the contender to insert. If retention
removes the winner before comparison, intake attempts insertion again. Three insert/compare
observations without a visible winner throw `System.Data.DBConcurrencyException` without acceptance;
review native SELECT/RLS visibility or retry the caller-owned transaction after contention.
There is no application-level JSON hash/canonicalization engine.

Deduplication lasts while the receipt remains. Explicit [processed-receipt cleanup](inbox-retention.md)
ends that evidence: an old delivery can queue and execute again. ReceiptId identifies one
retained receipt generation, separately from the wire delivery key. Conditional operator retry
requires both observed ReceiptId and revision so an old request cannot target a later generation.

## Separate local processing

Use a fresh scope/context per attempt. The optional worker does so automatically.

```csharp
await using var scope = services.CreateAsyncScope();
var database = scope.ServiceProvider.GetRequiredService<RenderDbContext>();
var processor = scope.ServiceProvider.GetRequiredService<IInboxProcessor<RenderDbContext>>();
var handler = scope.ServiceProvider
    .GetRequiredKeyedService<IInboxHandler<RenderDbContext>>("rendering.jobs");
await using var transaction = await database.Database.BeginTransactionAsync(
    IsolationLevel.ReadCommitted, cancellationToken);
InboxProcessingResult result = await processor.ProcessNextAsync(
    transaction.GetDbTransaction(), "rendering.jobs", handler, cancellationToken);
await transaction.CommitAsync(CancellationToken.None);
```

The step runs in the caller's ReadCommitted transaction and the caller commits it. Commit when a
result returns; when the step throws, roll back or dispose the transaction. Without the commit,
neither completion nor a recorded failure persists. The step rejects an ambient transaction.
`EfMessaging.ProcessInTransactionAsync<TContext>` is this begin/step/commit body for a scoped
context. FOR UPDATE SKIP LOCKED selects
one currently eligible row for that subscription and holds its lock through local handler work.
A concurrent processor skips it and may handle another eligible row. Selection is best effort
by available/received time and delivery key, not FIFO. NoWork is not a globally empty backlog.

Multiple worker instances/processes can compete on the same subscription: their native row locks
exclude the same retained delivery while permitting other deliveries to run concurrently. Each
supplied worker processes sequentially; it does not manage a parallel pool, leader election or
partition assignment. Scale limits include database connections held through each handler,
business-row contention and idle polling. No throughput benchmark or optimal worker count is
claimed. Keep transactions short; a lease is not needed merely to add competing local processors.

IInboxHandler<TStore>.HandleAsync receives an InboxDelivery: the retained envelope and the
step's transaction. The consumer decodes, admits/establishes any tenant context before business
queries and writes bounded local effects on that transaction. It may enqueue a reply through
IOutbox<TStore> on the same transaction. An `EfInboxHandler<TContext>` stages tracked changes on
its injected context, whose transaction must be the delivery's, and the base class saves them
after the handler returns. Normal return permits completion; a handled business refusal
may therefore count as Processed. Handler exceptions fail the attempt. For an
`EfInboxHandler`, a normal return after the processing token is cancelled throws before the save
and records no failure, so the caller's rollback leaves the delivery claimable.

Handlers must retain the step's transaction and must not commit, roll back, replace it or
perform external effects in it. Enqueue external work instead. `EfInboxHandler` checks that
the context still holds the transaction before its save; this is a contract for trusted
application code, not a sandbox against manual native commits/SQL. A handler that commits or
rolls back the transaction also ends the step's savepoint, so the attempt throws
InboxFailureAccountingException, which faults the worker: the delivery stays pending with no
recorded failure, and anything the handler committed stays committed. Another context's writes
are not made atomic by resolving it in the same DI scope. Different deliveries touching the same
business row still need consumer constraints/version predicates; inbox exclusion is only per
retained delivery.

Handler and completion failures before commit roll back business effects, completion and
outgoing work, including an earlier save. A savepoint established after locking the delivery
permits local rollback and durable failure accounting while retaining that original lock. A keyed
consumer policy selects delayed retry or dead-letter state for these failures; omission retains
indefinite retry after the nonnegative RetryDelay. A retained envelope that cannot be rebuilt runs
no handler and takes no savepoint or policy: it is dead-lettered with `materialization-failed`
under the lock. A provider read failure records nothing. Accounting failure
preserves both errors and delivery identity in InboxFailureAccountingException, derived from
AggregateException. Cancellation or an unrecoverable transaction does
not force accounting. Dispose the failed scope; commit response loss remains ambiguous. See
[failure accounting and authorized retry](inbox-recovery.md) for counters, policy and migration obligations.

This local database protocol needs no expiring inbox lease, renewal or ClaimLost result.
Outbox transport publication retains its separate lease/fencing protocol because acceptance
happens outside the database transaction.

## Metadata and operational limits

MessageId is stable delivery identity. CorrelationId groups related work; CausationId identifies
its immediate cause. Neither deduplicates business work. A new reply commonly inherits correlation
and sets causation to the incoming MessageId. Consumers perform this explicit mapping; there is
no ambient Gloaming metadata runtime.

The sequential worker validates processor/handler binding at startup, invokes fresh scoped
attempts and applies positive idle/failure delays. A recorded processing failure returns
FailureRecorded, already logged by the processor, and the worker polls again at once; the failure
delay follows only an exception, which means no durable outcome is known.
InboxFailureAccountingException instead faults the worker without another poll. Native host
supervision chooses the host response (StopHost by default); Ignore leaves the worker faulted.
Repair/restart and health monitoring remain consumer-owned. It does not apply
migrations, bind tenants or subscribe/acknowledge transport. Cooperative cancellation reaches
the handler; non-cooperative work can still delay shutdown and retain a database lock. Keep
handlers bounded, local and cancellable.

Rows remain retained unless separately authorized [processed cleanup](inbox-retention.md) removes them.
Unprocessed and dead-lettered rows are preserved. Consumer-selected dead-letter state and
identity-preserving operator retry are supported; classification, admission, thresholds and
operator authority remain consumer-owned. Counters record confirmed failures rather than every
execution/crash. No automatic pruning, permanent duplicate registry, second dead-letter queue, batch/parallel worker, global
ordering, automatic upcasting or other-provider guarantee is supplied.

Executable references: [HTTP inbox receiver](../tests/Fixtures/InboxHost/README.md),
[separate-context broker round trip](../tests/Fixtures/BrokerJourney/README.md) and
[Inventory handler](../../../samples/Wholesale/modules/Inventory/Inventory/Messaging/StockIssueInboxHandler.cs).

TraceParent/TraceState are optional diagnostic fields, excluded from duplicate comparison.
The first committed intake retains its context even when equivalent retries carry different
send spans. See [observability](observability.md) for processing links, metrics and collection.

For explicit receiver-local historical decoding while retaining original schema/payload
deduplication evidence, see [queued-message compatibility](schema-compatibility.md).
