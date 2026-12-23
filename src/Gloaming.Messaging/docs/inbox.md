# Durable inbox setup and contract

Retain incoming delivery before acknowledging its transport, then process it separately.
Inbox-only use needs neither an outbox table/publisher nor event sourcing or context libraries.
PostgreSQL ([Gloaming.Messaging.Postgres](../Gloaming.Messaging.Postgres/README.md)), SQL Server
([Gloaming.Messaging.SqlServer](../Gloaming.Messaging.SqlServer/README.md)) and SQLite
([Gloaming.Messaging.Sqlite](../Gloaming.Messaging.Sqlite/README.md)) are the supported storage,
each from EF or plain ADO.NET. The examples use the PostgreSQL types; the other packages register
the same roles under their own prefixes (`AddSqlServerInbox`, `AddSqliteInboxProcessor`), and each
README states its locking and what differs on its database. Failure accounting, dead letters
and retry are in [inbox recovery](inbox-recovery.md).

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
services.AddScoped<IInboxTransactionSource<RenderDbContext>, EfInboxTransactionSource<RenderDbContext>>();
services.AddInboxWorker<RenderDbContext>("rendering.jobs",
    new WorkerPollingOptions(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)));
```

No marker/base DbContext, context discovery, automatic migrations, transport wiring or global
handler registry. All services are keyed by the owning store type, here the context; handler
bindings additionally use native keyed DI by subscription. `AddInboxHandler` is in
`Gloaming.Messaging`, so the module that owns the handler registers it; the worker comes from the
[hosting package](../Gloaming.Messaging.Hosting/README.md), which only the worker host
references. Each store binds one inbox
table, created from its package's DDL. Intake, processing and recovery read and write the table
with SQL on the caller's transaction; no EF model, query filter or save guard is involved.
Privileged SQL and bulk writes are outside this contract.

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
Both Queued and AlreadyReceived are provisional until that transaction commits. Acknowledge the
transport only after that commit: a failure between commit and acknowledgement redelivers, and
intake recognizes the retained identity without queueing duplicate work.

ReceiveAsync refuses, with `JsonException` and before it touches the transaction, a payload whose
JSON text is longer than the inbox's budget (`maximumPayloadBytes`, 1 MiB unless set); classify
it as an invalid envelope, which redelivery cannot fix. A delivery from a PostgreSQL outbox whose
publisher sends the dispatched payload text arrives without the whitespace JSONB renders, but
each number its producer wrote with an exponent arrives in positional form, up to 320 characters
longer. An inbox with the producer's budget can therefore refuse it after the producer
committed: give an inbox fed by a PostgreSQL outbox a budget that allows for that expansion, or
lower the producer's
([payload size across a hop](../Gloaming.Messaging/README.md#payload-size-across-a-hop)). A
PostgreSQL inbox hands its handler the payload the same way, without the rendering's whitespace.

The primary key is (SubscriptionKey, ProducerKey, MessageId). Subscription is a stable receiving
registration, selected from trusted configuration rather than the wire body. Multiple subscriptions
can independently retain a fan-out delivery; producer namespaces are independent. Renaming either
key changes deduplication/dispatch meaning and needs deliberate migration.

AlreadyReceived compares a retained row whether pending, dead-lettered or processed. Equal
MessageName, SchemaVersion, Payload, TenantKey, CorrelationId and CausationId are required.
Payloads compare as JSON values on every database
(`RetainedIncoming.HasSameContent`; PostgreSQL evaluates the same rule as JSONB equality):
property order, insignificant whitespace, string escapes and number spelling such as `1.0` for
`1` don't make a different payload, while array order does. Changed tenant metadata under the same key is a conflict,
not a new delivery. A conflict throws `InboxMessageConflictException`, which carries the
conflicting key without payload/tenant details in its error text. Transport code must not treat
that conflict as accepted duplication. Trace context is not compared
([observability](observability.md)).

When intake can observe neither its own insert nor a retained row, for example because row
security hides the retained key or retention deletes it concurrently, it throws
`System.Data.DBConcurrencyException` without acceptance; review SELECT/row-security visibility or
retry the caller-owned transaction. How many observations precede that exception differs per
database ([PostgreSQL](../Gloaming.Messaging.Postgres/README.md#inbox-intake-and-processing),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql),
[SQLite](../Gloaming.Messaging.Sqlite/README.md#inbox-intake-and-processing)). A duplicate result
observes retained evidence at the comparison; it does not pin that receipt until transport
acknowledgement. There is no application-level JSON hash/canonicalization engine.

Each retained receipt generation has a `ReceiptId`: an immutable, nonempty UUID generated at
intake, separate from the delivery key and the wire MessageId. Duplicate intake and operator retry
keep it; a new intake after the receipt is deleted gets another. It grants no authority.
Deduplication lasts while the receipt remains; explicit
[processed-receipt cleanup](inbox-retention.md) ends that evidence.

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

The step runs in the caller's transaction and the caller commits it. Commit when a result
returns; when the step throws, roll back or dispose the transaction. Without the commit,
neither completion nor a recorded failure persists.
`EfInboxTransactionSource<TContext>` begins this transaction through a scoped context for the
optional worker, which runs the step and commits. The step locks one currently eligible delivery of the subscription, sets a savepoint,
calls the handler, then records completion, or rolls back to the savepoint and records the
failure. It holds the lock through handler work, completion and the caller's commit. Selection
is best effort by available/received time and delivery key, not FIFO. NoWork is not a globally
empty backlog. Local business effects, processing completion and newly produced outbox work
commit together.

On PostgreSQL and SQL Server the lock is a row lock: a concurrent processor skips the delivery
and may handle another eligible one, so several worker instances or processes can compete on the
same subscription. On SQLite it is the database write lock, and every other writer waits
([SQLite limits](../Gloaming.Messaging.Sqlite/README.md#limits)). Each supplied worker processes
sequentially; it does not manage a parallel pool, leader election or partition assignment. Scale
limits include database connections held through each handler, business-row contention and idle
polling. No throughput benchmark or optimal worker count is claimed. Keep transactions short.

IInboxHandler<TStore>.HandleAsync receives an InboxDelivery: the retained envelope and the
step's transaction. The consumer decodes, admits/establishes any tenant context before business
queries and writes bounded local effects on that transaction. It may enqueue a reply through
IOutbox<TStore> on the same transaction. An
[`EfInboxHandler<TContext>`](../Gloaming.Messaging.EntityFrameworkCore/README.md#ef-inbox-handlers)
stages tracked changes on its context and saves them after the handler returns. Normal return
permits completion; a handled business refusal may therefore count as Processed. Handler
exceptions fail the attempt.

Handlers must retain the step's transaction and must not commit, roll back, replace it or
perform external effects in it. Enqueue external work instead. This is a contract for trusted
application code, not a sandbox against manual native commits/SQL. A handler that commits or
rolls back the transaction, whether or not it then begins another, also ends the step's savepoint,
so the attempt throws
[`InboxFailureAccountingException`](inbox-recovery.md#what-commits-after-a-failure): the delivery
stays pending with no recorded failure, anything the handler committed stays committed, and an
`EfInboxHandler<TContext>` leaves none of its tracked changes stored.

When a handler ends the step's transaction with ADO.NET or SQL text on PostgreSQL and returns with
another one open on the same connection, or sends `COMMIT` as SQL text on SQLite, the exception's
`ProcessingFailure`, which is also its inner exception, is the driver's error that the savepoint
`gloaming_inbox_work` does not exist. After a closed connection, or a replacement through EF's
`Database` methods, it is an `InvalidOperationException` that says the handler must retain the
transaction.

SQLite differs in one case: Microsoft.Data.Sqlite does not learn of a `COMMIT` sent as SQL text.
If the handler begins no other transaction after it, the step's completion and an EF handler's
tracked changes commit on their own. The delivery is then processed, although the step throws.
Disposing the transaction throws the driver's `SqliteException` as well. With the worker that
exception replaces the step's, so the worker logs an ordinary processing error, not the critical
one for unconfirmed failure accounting.

A handler must close its readers before it returns. On SQLite, a return while a reader of a
writing statement such as `INSERT ... RETURNING` is still open makes the step return
`FailureRecorded` and roll the handler's writes back, because SQLite releases no savepoint while
such a statement runs. Committing with the reader still open fails too, and then nothing is
recorded.

Another context's writes are not made atomic by resolving it in the same DI scope. Different
deliveries touching the same business row still need consumer constraints/version predicates;
inbox exclusion is only per retained delivery.

Handler and completion failures roll back business effects, completion and outgoing work,
including an earlier save, to the savepoint, and the step records the failure under the
original lock; [inbox recovery](inbox-recovery.md) states the policy, counters, exceptions and
migration obligations. This local database protocol needs no expiring inbox lease, renewal or
ClaimLost result. The outbox keeps its lease because acceptance happens outside the database
transaction.

The optional sequential worker's polling, delays and supervision are the
[hosting package's](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract). It
does not apply migrations, bind tenants or subscribe/acknowledge transport. Cooperative
cancellation reaches the handler; non-cooperative work can still delay shutdown and retain a
database lock. Keep handlers bounded, local and cancellable.

Rows remain retained unless separately authorized [processed cleanup](inbox-retention.md) removes
them; unprocessed and dead-lettered rows are preserved.

Executable references: [standalone delivery workers](../samples/Delivery/README.md) and the
[Inventory handler](../../../samples/Wholesale/modules/Inventory/Inventory/Reservations/StockReservationHandler.cs).
For receiver-local historical decoding while retaining original schema/payload deduplication
evidence, see [queued-message compatibility](schema-compatibility.md).
