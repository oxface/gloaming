# PostgreSQL outbox and inbox storage

PostgreSQL storage for the [outbox and inbox roles](../Gloaming.Messaging/README.md#role-contracts)
over the caller's ADO.NET connection and transaction: enqueue, leased dispatch, deduplicated
intake, locked processing steps, dead letters, retention, backlog diagnostics and the tables'
DDL. The package references `Gloaming.Messaging` and Npgsql, and no EF, transport, hosting or
business contract. Plain Npgsql, Dapper and EF callers use the same types.

Each store can be constructed directly with a table identity and any dependencies it needs.
Constructing a store opens no connection, starts no worker and creates no table. DI is optional.

```bash
dotnet add package Gloaming.Messaging.Postgres
```

An EF caller also selects [Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md)
for the dispatch connection and the EF inbox handler base. Polling workers come from the
optional [hosting package](../Gloaming.Messaging.Hosting/README.md).

## Tables

A `StorageTable(schema, name)` from `Gloaming.Messaging` names one outbox or inbox table. Each
module owns its tables, schema and table names; modules can use separate schemas. The package
neither supplies nor consults EF mappings. Consumers can map selected columns for their own
read models or policy deployment; the native operations do not apply EF query filters.

`PostgresMessagingSchema.CreateOutboxTableSql(table)` and `CreateInboxTableSql(table)` return
the DDL as text: one `CREATE TABLE` with its database-clock defaults and check constraints,
followed by three `CREATE INDEX` statements for pending claims, dead-letter reads and
retention. Nothing runs it. Copy the literal text into a migration you own, such as
`migrationBuilder.Sql(...)` in an EF migration, a DbUp script or a plain SQL file, so a later
release's DDL never changes an applied migration. For example, to generate the two Billing table
statements for a DbUp or plain SQL migration:

```csharp
Console.WriteLine("CREATE SCHEMA IF NOT EXISTS billing;");
Console.WriteLine(PostgresMessagingSchema.CreateOutboxTableSql(new StorageTable("billing", "outbox")));
Console.WriteLine(PostgresMessagingSchema.CreateInboxTableSql(new StorageTable("billing", "inbox")));
```

The schema must exist before the table statements run. In an EF migration, call
`migrationBuilder.EnsureSchema("billing")` first, then pass the generated table DDL as a string
literal to `migrationBuilder.Sql(...)`. The
[Exports](../samples/Delivery/Exports/Migrations/20261216130638_InitialExports.cs) and
[Rendering](../samples/Delivery/Rendering/Migrations/20261216130641_InitialRendering.cs)
migrations show the complete text. Primary keys and indexes take PostgreSQL's default names,
which derive from the table name; the operations read no constraint or index name. Grants and
row-level security stay the consumer's.

The outbox row has a GUID primary key, JSONB payload, optional tenant key, correlation,
causation and W3C trace columns, database-clock queued and available times, a dispatched time,
lease token and expiry, bigint attempts, and the recovery columns: revision, failure counts,
last failure time and code, dead-letter time, redrive count and time. The inbox row's primary
key is (subscription, producer, message ID); it adds a database-generated `receipt_id`, received,
available and processed times and the same recovery columns. Check constraints enforce
nonnegative counts, consistent failure and redrive metadata, and exclusive completion and
dead-letter states. The pending index excludes completed and dead-lettered rows.

JSONB preserves JSON values, not original text formatting, property order or numeric spelling.
`JsonElement` is used for an owned opaque payload; no JSON query abstraction is provided.

## Identifiers

`StorageTable` keeps both names exactly as given and rejects a null or blank name or one
containing NUL with an `ArgumentException`. This package quotes each name with
`NpgsqlCommandBuilder.QuoteIdentifier`, so names are case-sensitive and may contain any other
character. PostgreSQL truncates an identifier longer than 63 UTF-8 bytes, which would alias two
configured tables, so every constructor, registration method, DDL function and static operation
rejects such a name with an `ArgumentException` before any database work. Grants and policies
the consumer writes name the same quoted identifiers.

## Transactions and isolation

| Operation | Takes | Requires | Commits |
| --- | --- | --- | --- |
| `PostgresOutbox.EnqueueAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresOutboxDispatcher.DispatchNextAsync` | An open connection with no transaction on it | Begins its own ReadCommitted transactions | The dispatcher, per transaction |
| `PostgresInbox.ReceiveAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresInboxProcessor.ProcessNextAsync` | The caller's transaction | ReadCommitted | The caller |
| Dead-letter `ListAsync`, `GetAsync`, `RetryAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresOutboxDiagnostics.ReadBacklogAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresOutboxRetention.DeleteCompletedBatchAsync`, `PostgresInboxRetention.DeleteProcessedBatchAsync` | The caller's transaction | ReadCommitted | The caller |

ReadCommitted is Npgsql's and EF's default. Every operation rejects an ambient
`System.Transactions` transaction, and the ReadCommitted operations reject any other isolation
level, with `InvalidOperationException` before any SQL. Each statement uses the transaction's
connection; an ended transaction is refused by Npgsql or, when its connection was cleared, with
`InvalidOperationException`. Enqueue preserves the caller's isolation level, so RepeatableRead
and Serializable producers keep their native serialization errors.

## Timeouts

Commands set no `CommandTimeout`, so each inherits the connection string's `Command Timeout`
(Npgsql's default is 30 seconds). EF's command timeout setting doesn't apply to them; an EF
consumer that bounds both sets the connection string too. Lock waits, `statement_timeout` and
`lock_timeout` follow the database's own settings.

## Without EF

The store key is any type, here a `public sealed class Billing;` declared by the module. It
identifies the module's storage roles and is never resolved. The examples assume the Billing
migration has run and the application supplies admitted messages, a publisher and a decoder.
The business writes use the optional `Dapper` package on the same connections as the stores;
plain ADO.NET commands can use the same transactions.

```csharp
using Dapper;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Npgsql;

var outboxTable = new StorageTable("billing", "outbox");
var inboxTable = new StorageTable("billing", "inbox");
await using var dataSource = NpgsqlDataSource.Create(connectionString);
```

Enqueue with the business write, on one transaction:

```csharp
var outbox = new PostgresOutbox<Billing>(outboxTable);

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
await connection.ExecuteAsync(new CommandDefinition(
    "INSERT INTO billing.invoices (id, amount) VALUES (@Id, @Amount)",
    new { Id = invoiceId, Amount = amount }, transaction,
    cancellationToken: cancellationToken));
await outbox.EnqueueAsync(transaction, message, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Enqueue inserts the row at once; no change tracker, registry or save guard is involved. Commit
only when every write in the transaction succeeded, or the message commits without the business
change.

Dispatch on an open connection the caller owns:

```csharp
var dispatcher = new PostgresOutboxDispatcher<Billing>(
    outboxTable, publisher,
    new OutboxDispatchOptions(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
OutboxDispatchResult result = await dispatcher.DispatchNextAsync(connection, cancellationToken);
```

Retain an incoming delivery before acknowledging its transport, then process it in a separate
transaction with the subscription's handler:

```csharp
var inbox = new PostgresInbox<Billing>(inboxTable);
await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
{
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    await inbox.ReceiveAsync(transaction, "billing", incoming, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
}
// Only now acknowledge the transport.

var processor = new PostgresInboxProcessor<Billing>(
    inboxTable, new InboxProcessingOptions(TimeSpan.FromSeconds(1)));
await using var session = await dataSource.OpenConnectionAsync(cancellationToken);
await using var step = await session.BeginTransactionAsync(cancellationToken);
InboxProcessingResult processed = await processor.ProcessNextAsync(
    step, "billing", new InvoiceHandler(decodeInvoice), cancellationToken);
await step.CommitAsync(CancellationToken.None);

public sealed class InvoiceHandler(Func<IncomingMessage, (Guid Id, decimal Amount)> decode)
    : IInboxHandler<Billing>
{
    public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        var invoice = decode(delivery.Message); // consumer admission and decoding
        return delivery.Transaction.Connection!.ExecuteAsync(new CommandDefinition(
            "INSERT INTO billing.invoices (id, amount) VALUES (@Id, @Amount)",
            new { invoice.Id, invoice.Amount }, delivery.Transaction,
            cancellationToken: cancellationToken));
    }
}
```

Commit the step when a result returns. When it throws, dispose the transaction, which rolls it
back. The [non-EF suite](../tests/MessagingPostgres.Tests/NpgsqlStorageTests.cs) runs the
shared [storage behaviour suite](../tests/StorageBehaviour/StorageBehaviour.cs) this way, with no
`DbContext` and nothing registered.

### Dapper sample

The [Dapper sample](../samples/Dapper/Billing.cs) compiles the produce and consume paths above:
one Billing module keyed by the marker type `DapperModule`, its `InvoiceIssuer` writing an
invoice with Dapper and enqueueing its message on the caller's transaction, and an
`OrderPlacedHandler` writing the invoice for a consumed order on the delivery's transaction. Its
[test](../tests/MessagingPostgres.Tests/DapperSampleTests.cs) runs the shared storage behaviour
suite through that code against PostgreSQL. Commit keeps the invoice and its message, rollback
leaves neither, and a redelivered order leaves one invoice.

The consumer owns everything around the stores: the
[migration](../samples/Dapper/BillingMigration.cs), with the outbox and inbox DDL copied in as
literal text; the connection; the transaction, which it begins, passes to each call and commits
only when every write in it succeeded; and the choice of Dapper, which no Gloaming package
references.

## With EF

The EF examples use `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Storage`
with `Gloaming.Messaging`, `Gloaming.Messaging.EntityFrameworkCore` and
`Gloaming.Messaging.Postgres`. Begin the transaction through the context so EF's transaction
interceptors run. Inside an operation that already began one, pass
`database.Database.CurrentTransaction!.GetDbTransaction()`:

```csharp
var outbox = new PostgresOutbox<ExportDbContext>(ExportDbContext.Outbox);
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Decide and change business state using native concurrency predicates.
await outbox.EnqueueAsync(transaction.GetDbTransaction(), message, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The row is written before `SaveChanges`. A caller that catches a failed save and commits anyway
commits the message.

The dispatcher begins its transactions with ADO.NET on the connection it is given, so EF
transaction interceptors, including an RLS lane's per-transaction role check, do not run for
them; with EF, open the connection through `EfMessaging.OpenDispatchConnectionAsync`, which runs
the lane's connection-open check and refuses an already-open context connection. The
connection stays open until the context closes it or is disposed. Use a fresh context for
this dispatch call:

```csharp
var dispatcher = new PostgresOutboxDispatcher<ExportDbContext>(
    ExportDbContext.Outbox, publisher,
    new OutboxDispatchOptions(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));
var result = await dispatcher.DispatchNextAsync(
    await dispatchDatabase.OpenDispatchConnectionAsync(cancellationToken), cancellationToken);
```

For inbox processing, begin a ReadCommitted transaction on the same context that the
`EfInboxHandler<TContext>` uses to save its tracked changes. This example uses Delivery's
[`RenderExportHandler`](../samples/Delivery/Rendering/RenderExportHandler.cs):

```csharp
var processor = new PostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, new InboxProcessingOptions(TimeSpan.FromSeconds(1)));
await using var transaction = await renderDatabase.Database.BeginTransactionAsync(
    System.Data.IsolationLevel.ReadCommitted, cancellationToken);
var result = await processor.ProcessNextAsync(
    transaction.GetDbTransaction(), RenderExportHandler.Subscription,
    new RenderExportHandler(renderDatabase), cancellationToken);
await transaction.CommitAsync(CancellationToken.None);
```

The [EF adapter](../Gloaming.Messaging.EntityFrameworkCore/README.md) describes the handler base and
the worker delegate bodies `EfMessaging.OpenDispatchConnectionAsync<TContext>` and
`EfMessaging.ProcessInTransactionAsync<TContext>`. The outbox suite's
[EF context harness](../tests/MessagingOutboxPostgres.IntegrationTests/EfContextStorageTests.cs)
runs the same behaviour suite through a context.

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddPostgresOutbox<TStore>(table)` | `IOutbox<TStore>` | Scoped |
| `AddPostgresOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddPostgresOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddPostgresInbox<TStore>(table)` | `IInbox<TStore>` | Scoped |
| `AddPostgresInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddPostgresInboxProcessor<TStore>(table, options)` | `IInboxProcessor<TStore>` | Scoped |

Each binds a scoped role: an inbox-only module needs no outbox table or publisher, and dead-letter
readers need no producer, worker or handler. The dispatcher registration resolves the scoped
`TPublisher` (registered as scoped unless already registered), an optional
`IOutboxFailurePolicy<TStore>` and a logger; it registers no global `IMessagePublisher`. The
processor resolves the `IInboxFailurePolicy<TStore>` keyed by the subscription from its scope
after a handler or completion failure and successful rollback to the savepoint. Unreadable
retained envelopes bypass the policy. A second dispatcher or processor registration for the
same store throws `InvalidOperationException`. Invalid table names and options throw at
registration.

## Failure codes

`MessagingFailureRules.IsCode` checks only that a code is nonblank and at most 128 UTF-16 code
units. Consumers must supply policy codes and exact code filters that PostgreSQL can store as
text: no NUL characters or unpaired UTF-16 surrogates. Use a safe, fixed vocabulary rather than
exception text, payload or credentials.

## Outbox dispatch

Each call claims one message in a short ReadCommitted transaction: `FOR UPDATE SKIP LOCKED`
skips locked candidates, and a fresh lease token, database-clock expiry and attempt increment
commit before publication. Selection is best effort by available time, queued time and message
ID, optionally restricted to [selected routes](../docs/route-selection.md); it is not FIFO.
Publication runs outside any transaction, and no row lock is held during network work.
Completion or retry requires the same token, an undispatched row and an unexpired lease, so a
stale publisher cannot complete or defer a successor's claim.

The dispatcher gives the publisher a cancellation budget of three quarters of `LeaseDuration`,
measured from before the claim. If the publisher throws `OperationCanceledException` on that
budget and the caller has not cancelled, the dispatcher records a `TimeoutException` as a
publication failure. The remaining quarter leaves time for fenced accounting. Cancellation
cannot stop a publisher that ignores its token; if it outlasts the lease, its result is
`ClaimLost` and a successor may publish again. Give the transport client a deadline well
below three quarters of the lease; the
[Delivery sample](../samples/Delivery/README.md#guarantees-and-limits) pairs a 30-second lease
with a five-second publication deadline.

A publisher failure records a lease-fenced failure observation and the consumer policy's
delayed retry or dead-letter decision, then returns `FailureRecorded`. Without a policy, the
configured `RetryDelay` applies indefinitely. `LeaseDuration` must be positive and `RetryDelay`
nonnegative; the constructor throws `ArgumentOutOfRangeException` otherwise. A zero delay makes
the message claimable again at once; where a worker runs, use a positive delay or a policy that
dead-letters after a bounded number of attempts. There is no hidden producer or transport retry.
A retained row that current envelope admission rejects is dead-lettered with
`materialization-failed` under the same fence, without calling the publisher or its policy.
Unconfirmed failure accounting and unconfirmed completion throw
`OutboxFailureAccountingException` and `OutboxCompletionException`; see
[outbox recovery](../docs/outbox-recovery.md). Publication cancellation leaves the claim for
expiry, and transport acceptance stays uncertain.

Dispatch is privileged table-wide SQL across owners: it does not impersonate each tenant or
infer trust from the payload. Restrict who runs it and grant the dispatch login only what it
needs. At-least-once delivery needs continued dispatch, an accepting transport and retained
rows; duplicate effects remain the receiver's. There is no FIFO, global concurrency cap, lease
renewal, automatic pruning or exactly-once promise. Wholesale's
[Inventory RabbitMQ publisher](../../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/InventoryRabbitMqPublisher.cs)
is an executable publisher.

## Inbox intake and processing

A retained key combines subscription, producer and message ID. Intake inserts the delivery, or
compares it with the retained one: equal name, schema version, JSONB payload, tenant,
correlation and causation return `AlreadyReceived`, and different content throws
`InboxMessageConflictException`. Trace context is not compared. A separate ReadCommitted
statement observes a concurrent winning insert; if retention removed the winner, intake inserts
again. Three insert and compare observations that see neither a new row nor a retained one throw
`System.Data.DBConcurrencyException`, for example under concurrent retention or row security
that hides the retained row. Payload equality uses JSONB values, including numeric equality,
not a lexical hash.

The processing step locks one eligible delivery of the subscription with
`FOR UPDATE SKIP LOCKED`, ordered by available time, received time and key, and holds it through
bounded handler work, completion and the caller's commit. No inbox lease expires while that
transaction is open. On a handler or completion failure, savepoint rollback undoes the local
effects while keeping the delivery lock, and SQL records only the failure accounting and the
consumer policy's retry or dead-letter decision, which the caller's commit makes durable.
Without a keyed policy, the nonnegative `RetryDelay` applies. A retained envelope that cannot be
rebuilt never reaches a handler: it is dead-lettered with `materialization-failed` under the
same lock and logged by message ID only. A provider read failure is not charged to the delivery.
Rollback, policy or accounting failure throws `InboxFailureAccountingException` with the
delivery identity and both errors; accounting is unconfirmed, not necessarily uncommitted.
Cancellation or connection loss may leave no recorded failure, and a commit response may be
ambiguous. See
[inbox setup](../docs/inbox.md) and [inbox recovery](../docs/inbox-recovery.md).

The protocol does not make another module, context or external side effect atomic. Different
deliveries touching shared business state still need native concurrency predicates.

## Dead letters, retention and diagnostics

`PostgresOutboxDeadLetters<TStore>` and `PostgresInboxDeadLetters<TStore>` list and get
dead-letter metadata in one exact lane and retry a row at its observed revision (and, for the
inbox, its `ReceiptId`). Every operation runs SQL on the caller's transaction, and the caller
commits. Reads see the rows the connection's login can see under PostgreSQL grants and row-level
security; EF query filters don't apply. Results exclude payload, tenant, correlation, tracing and
exception text. Cursors bind the table's schema and name, the lane and the failure-code filter.
Authorize every call in consumer code. See [outbox recovery](../docs/outbox-recovery.md) and
[inbox recovery](../docs/inbox-recovery.md).

`PostgresOutboxDiagnostics.ReadBacklogAsync(transaction, table, routeKey)` reads one route's
pending, eligible, delayed, leased and dead-letter counts and its oldest eligible age at one
database statement time. It takes no claims or row locks and includes the caller's own uncommitted
writes. For committed-only monitoring, use a separate ReadCommitted transaction with no pending
writes. A metadata-only SELECT role needs six lifecycle columns and schema USAGE; see
[outbox backlog](../docs/outbox-observability.md).

`PostgresOutboxRetention.DeleteCompletedBatchAsync(transaction, table, routeKey, completedBefore,
batchSize)` and `PostgresInboxRetention.DeleteProcessedBatchAsync(transaction, table,
subscriptionKey, producerKey, processedBefore, batchSize)` delete at most 1–1000 completed rows,
or processed receipts, strictly before a cutoff that is not in the database's future. Pending,
leased and dead-lettered work is kept. Returned counts are provisional until the caller commits;
rolling back restores the deleted rows. They need DELETE and six metadata columns, with no UPDATE
or payload read. Deleting a processed receipt
ends its deduplication evidence: an old delivery can queue and execute again. See
[outbox retention](../docs/outbox-retention.md) and [inbox retention](../docs/inbox-retention.md).

## Tenancy and row security

The optional `tenant_key` column holds the envelope's TenantKey. Storage does not consult
EF mappings, ownership filters or save guards. Before enabling tenant-scoped recovery on a
shared table that previously relied on EF filters, install and verify equivalent PostgreSQL row
policies under the actual recovery login, or use separate tenant stores. A route or subscription
key alone does not restrict an inspection to one tenant. An EF consumer whose policies are
deployed from its model can map the tenant column read-only and exclude it from migrations, as
the Sales [reply lane](../../../samples/Wholesale/modules/Sales/Sales/SalesReservationReplyDatabase.cs)
does. Intake, processing and dead-letter reads under row security need the delivery visible to
the login; a hidden retained key makes intake throw `DBConcurrencyException`.

## Payload budget

Envelopes admit at most 1 MiB of canonical JSON: the UTF-8 length of the payload's PostgreSQL
JSONB text rendering, in which every number appears in full positional form. See
[payload admission](../Gloaming.Messaging/README.md#payload-admission). Intake and enqueue
receive envelopes admitted before any SQL runs, so this package writes only payloads within the
budget. Processing and dispatch admit an envelope again when they rebuild it from a row. That
check rejects a row another writer stored beyond the budget only after PostgreSQL has rendered
it and the worker has read it in full, so it does not bound the read.

## Observability

Dispatch and processing attempts emit the `Gloaming.Messaging` activity source and meter through
the public [instrumentation API](../Gloaming.Messaging/README.md#instrumenting-a-transport-or-provider).
The dispatcher and processor log each failed attempt while its activity is current, through the
logger passed to their constructor or, when registered, `ILogger<PostgresOutboxDispatcher<TStore>>`
and `ILogger<PostgresInboxProcessor<TStore>>`. See
[durable message observability](../docs/observability.md) for the retained W3C context
columns, signal names and host-owned exporter configuration.
