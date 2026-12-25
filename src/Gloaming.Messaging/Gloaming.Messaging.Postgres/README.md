# PostgreSQL messaging storage

PostgreSQL storage for the [Messaging roles](../Gloaming.Messaging/README.md#role-contracts)
over the caller's ADO.NET connection and transaction: enqueue, leased dispatch, deduplicated
intake, locked processing steps, dead letters, retention, backlog diagnostics, due intents,
contribution sets, recurrence, [workflows](#workflows), the tables' DDL and
[its verification](#verifying-the-tables). The package references
`Gloaming.Messaging`, `Gloaming.StorageVerification.Postgres` and Npgsql, and no EF, transport, hosting or business contract. Plain Npgsql, Dapper and EF callers use the same types.

```bash
dotnet add package Gloaming.Messaging.Postgres
```

The shared contracts are in the guides: [outbox](../docs/outbox.md),
[outbox recovery](../docs/outbox-recovery.md), [inbox](../docs/inbox.md),
[inbox recovery](../docs/inbox-recovery.md), retention ([outbox](../docs/outbox-retention.md),
[inbox](../docs/inbox-retention.md), [due intents](../docs/due-intents.md#retention)), [backlog](../docs/outbox-observability.md),
[due intents](../docs/due-intents.md), [contribution sets](../docs/contributions.md),
[recurrence](../Gloaming.Messaging.Recurrence/README.md), [workflows](../docs/workflows.md) and
[observability](../docs/observability.md). This page covers PostgreSQL setup and what is
specific to PostgreSQL. An EF caller also selects
[Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md)
for the dispatch connection and the EF inbox handler base. Polling workers come from the
optional [hosting package](../Gloaming.Messaging.Hosting/README.md).

## Tables

A `StorageTable(schema, name)` from `Gloaming.Messaging` names one table. Each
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

`CreateDueIntentTableSql(table)` and `CreateContributionTablesSql(sets, contributions)` return the
DDL of the optional [due-intent](../docs/due-intents.md) and
[contribution-set](../docs/contributions.md) tables the same way. The due-intent table has a partial
index over pending occurrences in release order, another over released and cancelled ones for
retention, and a unique message ID. Contributions reference
their set. All four tables of a module belong in one database, because the operations write them in
one transaction. `CreateRecurringIntentTableSql(table)` returns the DDL of the
[recurrence](../Gloaming.Messaging.Recurrence/README.md) generation table, which belongs beside the
due-intent table, and `CreateWorkflowTableSql(table)` returns the DDL of the [workflow](#workflows) table.

The schema must exist before the table statements run. In an EF migration, call
`migrationBuilder.EnsureSchema("billing")` first, then pass the generated table DDL as a string
literal to `migrationBuilder.Sql(...)`. The
[Rendering](../samples/Delivery/Rendering/Migrations/20261216130641_InitialRendering.cs)
migration shows the complete text. Or map the tables with the optional
[Gloaming.Messaging.EntityFrameworkCore.Postgres](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md),
and EF writes the migrations. Primary keys and indexes take PostgreSQL's default names,
which derive from the table name; the operations read no constraint or index name. Grants and
row-level security stay the consumer's.

The outbox row has a GUID primary key, JSONB payload, optional tenant key, correlation,
causation and W3C trace columns, database-clock queued and available times, a dispatched time,
lease token and expiry, bigint attempts, and the recovery columns: revision, failure counts,
last failure time and code, dead-letter time, redrive count and time. The inbox row's primary
key is (subscription, producer, message ID); it adds a database-generated `receipt_id`
(`gen_random_uuid()`), received, available and processed times and the same recovery columns.
Check constraints enforce nonnegative counts, consistent failure and redrive metadata, and
exclusive completion and dead-letter states. The pending index excludes completed and
dead-lettered rows.

JSONB preserves JSON values, not original text formatting, property order or numeric spelling.
`JsonElement` is used for an owned opaque payload; no JSON query abstraction is provided.

## Verifying the tables

Beside each DDL function, a `Verify…TableAsync` method compares a live table with the table that this
version's DDL text creates. Call it after you change a table by hand, or to check that your
migrations produce the tables of the version you upgrade to:

```csharp
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await PostgresMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
await PostgresMessagingSchema.VerifyInboxTableAsync(connection, inboxTable, cancellationToken);
```

It returns when the table lacks nothing. Otherwise it throws `InvalidOperationException`, whose
message lists every difference of that table:

```text
Gloaming storage verification failed:
- outbox table billing.outbox: column last_redriven_at is missing; expected timestamp with time zone.
- outbox table billing.outbox: index is missing: USING btree (available_at, queued_at, message_id) WHERE ((dispatched_at IS NULL) AND (dead_lettered_at IS NULL)).
```

`VerifyDueIntentTableAsync`, `VerifyContributionTablesAsync`, `VerifyRecurringIntentTableAsync` and
`VerifyWorkflowTableAsync` do the same for the other tables. Gloaming calls none of them. You choose
where to:

- **In a test** that runs your migrations against a real PostgreSQL. An upgrade that needs a table
  change then fails there.
- **In a deployment step**, after the migrations and before the new version starts.
- **At startup**, so that a worker stops instead of running on a table it can't use. The
  [Delivery worker](../samples/Delivery/Worker/WorkerSetup.cs) does this. Several replicas can
  verify at the same time. A verification waits while an uncommitted migration changes its table.

A missing column together with a column that is not in the DDL text usually means a rename: rename
the old column and keep its data.

The method looks in one direction, from the DDL text to the live table:

| | |
| --- | --- |
| Reported | A missing table or column; another type, length, collation, nullability or default; a missing or different primary key, foreign key, check or index; a check that is `NOT VALID` or `NOT ENFORCED`; an invalid index; a column of your own that is `NOT NULL` without a default, because the stores' inserts leave it out |
| Accepted | Your other columns, indexes and constraints; other names for constraints and indexes; a `tenant_key` tightened to `NOT NULL`; a unique constraint in place of the unique index, unless it is deferrable; storage parameters such as `fillfactor` |
| Not seen | Grants, row-level security and policies, triggers and rules, rows, whether a table is `UNLOGGED`, and a column of your own whose domain is `NOT NULL` without a default, which PostgreSQL's catalog calls nullable. A unique index, check, trigger or policy can refuse a write, whether it is your own or one left from an earlier version, and the method doesn't report it; drop what a changed definition replaces |

It reads the catalog, not the rows, so its cost doesn't grow with the table. It creates a temporary
table from the DDL text in a transaction that it always rolls back, and changes nothing in your
schema. The connection must have no transaction, whether begun through Npgsql or with SQL text, and
no ambient transaction may be current; the method refuses both with `InvalidOperationException` and
leaves the transaction as it was. The login needs the `TEMPORARY` privilege on the database, which
PostgreSQL grants to every role by default. It needs no `CREATE` on a schema and no right on the
table itself. Without `TEMPORARY`, or on a read-only connection such as one to a hot standby, it
throws `InvalidOperationException`, whose message names what is missing. Any other failure is
Npgsql's own exception.

## Identifiers

This package quotes each `StorageTable` name with `NpgsqlCommandBuilder.QuoteIdentifier`, so
names are case-sensitive and may contain any character `StorageTable` accepts. PostgreSQL
truncates an identifier longer than 63 UTF-8 bytes, which would alias two configured tables, so
every constructor, registration method, DDL function and static operation rejects such a name
with an `ArgumentException` before any database work. Grants and policies the consumer writes
name the same quoted identifiers.

## Transactions and isolation

| Operation | Takes | Requires | Commits |
| --- | --- | --- | --- |
| `PostgresOutbox.EnqueueAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresOutboxDispatcher.DispatchNextAsync` | An open connection with no transaction on it | Begins its own ReadCommitted transactions | The dispatcher, per transaction |
| `PostgresInbox.ReceiveAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresInboxProcessor.ProcessNextAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresDueIntents.StageAsync`, `PostgresContributionSets.RegisterAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresDueIntents.SuppressAsync`, `SuppressPendingAsync`, `ReleaseAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresContributionSets.AddAsync`, `TimeoutAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresRecurringIntents.RegisterAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresRecurringIntents.PlanAsync`, `StopAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresWorkflow.StartAsync`, `HandleReplyAsync`, `SignalAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresWorkflow.ReadAsync` | The caller's transaction | Any isolation level | The caller |
| Dead-letter `ListAsync`, `GetAsync`, `RetryAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresOutboxDiagnostics.ReadBacklogAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresMessagingSchema.Verify…Async` | An open connection with no transaction on it | Begins its own transaction | Nobody; the method rolls it back |
| `PostgresOutboxRetention.DeleteCompletedBatchAsync`, `PostgresInboxRetention.DeleteProcessedBatchAsync`, `PostgresDueIntentRetention.DeleteClosedBatchAsync` | The caller's transaction | ReadCommitted | The caller |

ReadCommitted is Npgsql's and EF's default. The ReadCommitted operations reject any other
isolation level with `InvalidOperationException` before any SQL. Each statement uses the
transaction's connection; an ended transaction is refused by Npgsql or, when its connection was
cleared, with `InvalidOperationException`.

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

Dispatch on an open connection the caller owns:

```csharp
var dispatcher = new PostgresOutboxDispatcher<Billing>(
    outboxTable, publisher,
    new OutboxDispatchOptions()); // A 30-second lease and a 5-second retry delay.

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
    inboxTable, retryDelay: TimeSpan.FromSeconds(1));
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
`Gloaming.Messaging.Postgres`. Begin the transaction through the context and pass
`GetDbTransaction()`, as the [enqueue example](../docs/outbox.md#enqueue) shows; inside an
operation that already began one, pass `database.Database.CurrentTransaction!.GetDbTransaction()`.
Open the dispatcher's connection through a fresh context with
[`OpenDispatchConnectionAsync`](../Gloaming.Messaging.EntityFrameworkCore/README.md#transactions-from-the-context):

```csharp
var dispatcher = new PostgresOutboxDispatcher<ExportDbContext>(
    ExportDbContext.Outbox, publisher,
    new OutboxDispatchOptions()); // A 30-second lease and a 5-second retry delay.
var result = await dispatcher.DispatchNextAsync(
    await dispatchDatabase.OpenDispatchConnectionAsync(cancellationToken), cancellationToken);
```

For inbox processing, begin a ReadCommitted transaction on the same context that the
`EfInboxHandler<TContext>` uses to save its tracked changes. This example uses Delivery's
[`RenderExportHandler`](../samples/Delivery/Rendering/RenderExportHandler.cs):

```csharp
var processor = new PostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, retryDelay: TimeSpan.FromSeconds(1));
await using var transaction = await renderDatabase.Database.BeginTransactionAsync(
    System.Data.IsolationLevel.ReadCommitted, cancellationToken);
var result = await processor.ProcessNextAsync(
    transaction.GetDbTransaction(), RenderExportHandler.Subscription,
    new RenderExportHandler(renderDatabase), cancellationToken);
await transaction.CommitAsync(CancellationToken.None);
```

The [EF context suite](../tests/MessagingPostgres.Tests/EfContextStorageTests.cs) runs the same
behaviour suite through a context.

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddPostgresOutbox<TStore>(table, maximumPayloadBytes)` | `IOutbox<TStore>` | Scoped |
| `AddPostgresOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddPostgresOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddPostgresInbox<TStore>(table, maximumPayloadBytes)` | `IInbox<TStore>` | Scoped |
| `AddPostgresInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddPostgresInboxProcessor<TStore>(table, retryDelay)` | `IInboxProcessor<TStore>` | Scoped |
| `AddPostgresDueIntents<TStore>(table, outbox, maximumPayloadBytes)` | `IDueIntents<TStore>` | Scoped |
| `AddPostgresContributionSets<TStore>(sets, contributions, maximumPayloadBytes, maximumExpected)` | `IContributionSets<TStore>`, over the store's registered `IOutbox` and `IDueIntents` | Scoped |
| `AddPostgresRecurrence<TStore>(table)` | `PostgresRecurringIntents<TStore>`, over the store's registered `IDueIntents` | Scoped |
| `AddPostgresWorkflow<TStore, TStart, TState>(table, definition)` | `IWorkflow<TStart, TState>`, over the store's registered `IOutbox` | Scoped |

The registrations resolve their dependencies as the
[role contracts](../Gloaming.Messaging/README.md#role-contracts) state.

Each method also records its tables under `TStore`, so that
[one call](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered)
verifies the storage of everything registered.

## Failure codes

Policy codes and dead-letter code filters follow the
[shared code rules](../Gloaming.Messaging/README.md#failure-codes), which refuse the NUL characters
and unpaired UTF-16 surrogates that Npgsql's strict UTF-8 cannot send.

## Outbox dispatch

Each claim runs in a short ReadCommitted transaction: `FOR UPDATE SKIP LOCKED` skips locked
candidates, and the claim commits before publication. Completion and failure accounting are each one
`UPDATE` on the message ID and lease token in another short transaction. The token is the fence, so
an expired lease that no successor claimed still records the outcome.

## Inbox intake and processing

Intake runs `INSERT … ON CONFLICT DO NOTHING`, then compares a conflicting delivery with the
retained one in a separate ReadCommitted statement, which observes a concurrent winner once it
commits. A rolled-back winner lets the contender insert, and if retention removed the winner
before the comparison, intake inserts again. Three insert-and-compare observations that see
neither a new row nor a retained one throw `System.Data.DBConcurrencyException`. Payloads
compare as JSON values: object property order, whitespace and equal numeric spellings are
equivalent, while array order and changed values are not. Intakes of distinct identities never
wait for each other.

The processing step locks one eligible delivery with `FOR UPDATE SKIP LOCKED`, ordered by
available time, received time and key, and holds the row lock until the caller's transaction
ends. The handler, like an outbox publisher, receives the payload as JSONB renders it without
the whitespace that rendering adds
([payload size across a hop](../Gloaming.Messaging/README.md#payload-size-across-a-hop)).

## Due intents and contribution sets

Release is one statement: a `FOR UPDATE SKIP LOCKED` selection from the pending index, the `UPDATE`
that marks the rows released and the `INSERT … SELECT` that copies their envelopes into the outbox
table. The payload stays JSONB throughout. Suppression, adding a contribution and timing out a set
lock their rows with `FOR UPDATE` and wait for a holder; cancelling the token ends the wait. Staging
and registration are plain inserts.

## Workflows

`PostgresWorkflow` stores [durable continuations](../docs/workflows.md) in the table that
`CreateWorkflowTableSql(table)` describes: one row per workflow with the primary key
`(workflow_type, id)`, both key texts under the `C` collation, and JSONB input, state and operations.
`status` is 1 while the workflow waits for a reply, 2 when it is completed and 3 while it waits for
input. The definition's workflow type is text of at most 256 characters, like the tenant key.

A turn reads its row with `FOR UPDATE`, so a competing turn waits until the open one's transaction
ends. A start inserts with `ON CONFLICT DO NOTHING` and waits the same way for a transaction that
has inserted its ID, or in which a reply or signal for that ID found no workflow; starts of
different workflows don't wait for each other. `lock_timeout`, the command timeout and the
cancellation token bound every wait in this section.

Just before the workflow's method runs, a turn sets the savepoint `gloaming_workflow_method`; its
first write releases it. If the method ended the transaction and began another, released this
savepoint or an earlier one, or rolled back to an earlier one, the turn throws
`InvalidOperationException` and writes nothing. A method that rolls back to
`gloaming_workflow_method` itself only discards its own writes, and the turn doesn't notice that. A
turn that throws before that write, as when its method throws, leaves the savepoint open: roll back,
as after every operation that throws.

The locking read cannot see the row of a start that has not committed. So a start also takes a
transaction advisory lock, `pg_advisory_xact_lock` on `hashtextextended` of the table, the workflow
type and the ID, and a reply or signal that finds no row takes the same lock and reads once more. An
application's own advisory lock with the same 64-bit key would wait for this lock, and this lock for
it; a `pg_try_…` call would return false at once instead. Each start holds one entry of the server's
lock table, which `max_locks_per_transaction` and `max_connections` size, until its transaction
ends, so split a bulk start into several transactions.

When several replies arrive for a workflow that does not exist, each waits for the one before it and
is then refused with "No workflow exists". A reply holds the lock until its transaction ends or
rolls back to an earlier savepoint. An inbox processing step rolls a refused reply back to its
savepoint before it records the failure, so the next worker's reply waits only that long.

The runtime login needs `SELECT` and `UPDATE` on the table for replies and signals, `INSERT` as well
for starts, and `INSERT` on the outbox. A start needs `UPDATE` too, because every turn, a start
included, begins with the locking read. Row-level security covers the workflow's SQL as it covers
yours, and the `UPDATE` policy has to pass for the locking read as well: a reply or signal whose row
it hides fails with "No workflow exists". An ID that a hidden row uses is refused with
`InvalidOperationException`. The
[row security tests](../tests/MessagingPostgres.Tests/WorkflowBehaviour.RowSecurity.cs) run
a start, a turn and a read with these grants under a tenant policy. A table created again starts
without grants, policies and row security.

## Tenancy and row security

The optional `tenant_key` column holds the envelope's TenantKey. Storage does not consult
EF mappings, ownership filters or save guards, so EF filters never scope it. Before enabling
tenant-scoped recovery on a shared table, install and verify equivalent PostgreSQL row
policies under the actual recovery login, or use separate tenant stores. A route or subscription
key alone does not restrict an inspection to one tenant. An EF consumer whose policies are
deployed from its model can map the tenant column read-only and exclude it from migrations.
Intake, processing and dead-letter reads under row security need the delivery visible to the
login; a hidden retained key makes intake throw `DBConcurrencyException`.

Under
[`UseRls`](../../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md)
the tenant is fixed before the processing step reads a delivery: the interceptor takes the scope's
tenant when EF begins the transaction and sets it for that transaction. The step then sees one
tenant's deliveries, and `NoWork` means that this tenant has none. The tenant can't come from the
delivery, because its row is hidden until the tenant is set. The
[composition test](../../../tests/ContextComposition.Tests/RlsContextProcessingTests.cs) runs the
step on such a context.

A processor that serves several tenants therefore loops over the tenants it admits. For each one it
runs steps until `NoWork`, each in a new scope with that tenant initialized and in its own
transaction. The
[row security tests](../tests/MessagingInboxPostgres.IntegrationTests/RowSecurityTests.cs) run the
step, its failure accounting and the dead-letter store under a tenant policy, without `UseRls`.