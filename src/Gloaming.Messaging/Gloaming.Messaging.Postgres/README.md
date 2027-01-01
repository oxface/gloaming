# Gloaming.Messaging.Postgres

The PostgreSQL stores for Gloaming.Messaging, on the caller's Npgsql connection and transaction: outbox,
inbox, dead letters, retention, backlog reads, due intents, contribution sets, recurrence and workflows,
with the DDL of their tables.

## When to use it

Your module keeps its data in PostgreSQL, through Npgsql, Dapper or EF Core, and its messages must commit
with its business writes.

## Install

```bash
dotnet add package Gloaming.Messaging.Postgres
```

It brings `Gloaming.Messaging`, `Gloaming.AdoNet.Postgres`, `Gloaming.StorageVerification.Postgres` and Npgsql,
and no EF Core, transport or workers. The server is PostgreSQL 16 or later: the DDL of the
[recurring generations](#tables) table uses the
[`IS JSON`](https://www.postgresql.org/docs/16/functions-json.html#FUNCTIONS-SQLJSON-MISC) predicate.

## Example

A business write with Dapper and its message, in one transaction. The store key is any type, here a
`public sealed class Billing;` declared by the module. It names the module's stores and is never resolved:

```csharp
using Dapper;
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;
using Npgsql;

var outbox = new PostgresOutbox<Billing>(new StorageTable("billing", "outbox"));
await using var dataSource = NpgsqlDataSource.Create(connectionString);

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
await connection.ExecuteAsync(new CommandDefinition(
    "INSERT INTO billing.invoices (id, amount) VALUES (@Id, @Amount)",
    new { Id = invoiceId, Amount = amount }, transaction,
    cancellationToken: cancellationToken));
await outbox.EnqueueAsync(transaction, message, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

[Without EF](#without-ef) and [With EF](#with-ef) go on with dispatch and processing.

## Guides

- [The guides of the family](../README.md#guides): the contract for every database. This page adds what is
  specific to PostgreSQL.
- [Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md): for an EF
  application, the dispatch connection and the base class of an inbox handler.
- [Gloaming.Messaging.EntityFrameworkCore.Postgres](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md):
  an EF application can map the tables instead of copying the DDL, and EF writes the migrations.
- [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md): workers that poll.
- [Storage verification](../../Gloaming.StorageVerification/README.md): what the check of a table reports.
- [Dapper sample](../samples/Dapper/): a module that enqueues and consumes with Dapper, with
  [its migration](../samples/Dapper/BillingMigration.cs).

## Tables

A `StorageTable(schema, name)` names one table. Each module owns its tables and their names, and modules
can use separate schemas. All tables of a module belong in one database, because the operations write them
in one transaction.

These methods of `PostgresMessagingSchema` return the DDL as text. Nothing runs it: copy the literal text
into a migration you own, such as `migrationBuilder.Sql(...)`, a DbUp script or a plain SQL file, so that
a later release's DDL never changes an applied migration.
[Before 1.0 a release may change a table](../../../docs/compatibility.md#pre-10-versions).

| Method | Table | Indexes beside the primary key |
| --- | --- | --- |
| `CreateOutboxTableSql(table)` | [Outbox](../docs/outbox.md) | Pending messages, dead letters, completed messages |
| `CreateInboxTableSql(table)` | [Inbox](../docs/inbox.md) | Pending deliveries, dead letters, processed deliveries |
| `CreateDueIntentTableSql(table)` | [Due intents](../docs/due-intents.md) | Pending occurrences in release order, closed ones, and a unique message ID |
| `CreateContributionTablesSql(sets, contributions)` | [Contribution sets](../docs/contributions.md) and their contributions, which reference their set | None |
| `CreateRecurringIntentTableSql(table)` | [Recurring generations](../docs/recurrence.md) | None |
| `CreateWorkflowTableSql(table)` | [Workflows](#workflows) | None |

```csharp
Console.WriteLine("CREATE SCHEMA IF NOT EXISTS billing;");
Console.WriteLine(PostgresMessagingSchema.CreateOutboxTableSql(new StorageTable("billing", "outbox")));
Console.WriteLine(PostgresMessagingSchema.CreateInboxTableSql(new StorageTable("billing", "inbox")));
```

The schema must exist before the table statements run; in an EF migration, call
`migrationBuilder.EnsureSchema("billing")` first. A
[migration of the Delivery sample](../samples/Delivery/Rendering/Migrations/20261216130641_InitialRendering.cs)
has the complete text.

- **Names.** The package quotes each name, so names are case-sensitive and may contain any character that
  `StorageTable` accepts. PostgreSQL truncates an identifier longer than 63 UTF-8 bytes, which would alias
  two tables, so every constructor, registration method, DDL method and static operation rejects such a
  name with an `ArgumentException` before any database work. Keys and indexes take PostgreSQL's default
  names, which derive from the table's name; the operations read no constraint or index name.
- **Keys.** Each text column of a primary key or an index is `character varying(256) COLLATE "C"`, so no
  index's order depends on the operating system's collation.
- **Outbox columns.** A GUID primary key, a JSONB payload, the optional tenant key, correlation, causation
  and W3C trace columns, queued, available and dispatched times, the lease's token and expiry, attempts, and
  the recovery columns: revision, failure counts, last failure time and code, dead-letter time, redrive
  count and time.
- **Inbox columns.** The primary key is (subscription, producer, message ID). The table has a
  database-generated `receipt_id`, received, available and processed times, and the same envelope and
  recovery columns.
- **Checks and defaults.** Defaults read the database clock. Check constraints enforce nonnegative counts,
  consistent failure and redrive metadata, and that a row is not both completed and dead-lettered.
- **JSONB** keeps JSON values, not the original text formatting, property order or numeric spelling.
- **A recurring generation's definition and progress** are `text`, because planning compares the stored
  definition character by character. The check `ck_recurrence_json` requires both to be JSON, so
  PostgreSQL refuses other text with error 23514, which names the check.
- **Grants and row security** stay yours. The stores consult no EF mapping and no EF query filter.
  Write the names in your grants and policies quoted, with the same spelling as in the `StorageTable`.

## Verifying the tables

Each DDL method has a `Verify…TableAsync` method beside it, which compares the live table with this version's
DDL text and throws when something is missing or different:

```csharp
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await PostgresMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
await PostgresMessagingSchema.VerifyInboxTableAsync(connection, inboxTable, cancellationToken);
```

[Storage verification](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered) says
when to call it and has one call for everything that is registered, and it lists
[what the check reports](../../Gloaming.StorageVerification/README.md#what-a-verification-reports) and
[what it needs](../../Gloaming.StorageVerification/README.md#what-it-needs).
Messaging's tables also accept a `tenant_key` tightened to `NOT NULL`. The
[Delivery worker](../samples/Delivery/Worker/WorkerSetup.cs) verifies its tables at startup.

## Transactions and isolation

| Operation | Takes | Requires | Commits |
| --- | --- | --- | --- |
| `PostgresOutbox.EnqueueAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresOutboxDispatcher.DispatchAsync` | An open connection with no transaction on it | Begins its own ReadCommitted transactions | The dispatcher, per transaction |
| `PostgresInbox.ReceiveAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresInboxProcessor.ProcessAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresDueIntents.StageAsync`, `PostgresContributionSets.RegisterAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresDueIntents.SuppressAsync`, `SuppressPendingAsync`, `ReleaseAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresContributionSets.AddAsync`, `TimeoutAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresRecurringIntents.RegisterAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresRecurringIntents.PlanAsync`, `StopAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresWorkflow.StartAsync`, `HandleReplyAsync`, `SignalAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresWorkflow.ReadAsync` | The caller's transaction | Any isolation level | The caller |
| Dead-letter `ListAsync`, `GetAsync`, `RedriveAsync`, `DiscardAsync` | The caller's transaction | Any isolation level | The caller |
| `PostgresOutboxDiagnostics.ReadBacklogAsync`, `PostgresInboxDiagnostics.ReadBacklogAsync`, `PostgresDueIntentDiagnostics.ReadBacklogAsync` | The caller's transaction | ReadCommitted | The caller |
| `PostgresMessagingSchema.Verify…Async` | An open connection with no transaction on it | Begins its own transaction | Nobody; the method rolls it back |
| `PostgresOutboxRetention.DeleteDispatchedBatchAsync`, `PostgresInboxRetention.DeleteProcessedBatchAsync`, `PostgresDueIntentRetention.DeleteClosedBatchAsync`, `PostgresWorkflowRetention.DeleteCompletedBatchAsync` | The caller's transaction | ReadCommitted | The caller |

The backlog reads and retention are static methods that need no registration. `AddPostgresOutboxBacklog`,
`AddPostgresOutboxRetention` and their `Inbox` and `DueIntent` counterparts, and
`AddPostgresWorkflowRetention`, register the same operations [as
roles](../Gloaming.Messaging/README.md#role-contracts), for code that names no database.

ReadCommitted is Npgsql's and EF's default. The ReadCommitted operations reject any other
isolation level with `InvalidOperationException` before any SQL. So does every operation beside an ambient
`System.Transactions` transaction. An ended transaction is refused by Npgsql or, when its connection was
cleared, with `InvalidOperationException`.

Commands set no `CommandTimeout`, so each inherits the connection string's `Command Timeout`
(Npgsql's default is 30 seconds). EF's command timeout setting doesn't apply to them; to bound both, set
the connection string too. Lock waits, `statement_timeout` and `lock_timeout` follow the database's own
settings.

**Cancellation.** Npgsql reports a command that is cancelled while it runs as `OperationCanceledException`,
but as a `PostgresException` when the statement ended with another error first: of a trigger that caught
the cancellation, or of a session that was ended. This package's operations throw
`OperationCanceledException` with your token in both cases and keep Npgsql's exception as the inner one.
They can't tell whether your cancellation caused that error, so read the inner exception, and don't take
the cancellation to mean that nothing happened. When PostgreSQL cancels a running statement, it aborts
your transaction. Roll it back. On an open connection, `CommitAsync(CancellationToken.None)` on a
transaction that is still aborted returns without an error and stores nothing, because PostgreSQL rolls
it back. Statements of your own report as Npgsql does. For those of a handler, see
[what a failure records](../docs/inbox-recovery.md#what-commits-after-a-failure).

## Without EF

These examples go on from the [first one](#example), with the same `dataSource`. The migration has run, and
the application supplies the publisher and the decoder:

```csharp
var outboxTable = new StorageTable("billing", "outbox");
var inboxTable = new StorageTable("billing", "inbox");
```

Dispatch on an open connection of your own:

```csharp
var dispatcher = new PostgresOutboxDispatcher<Billing>(
    outboxTable, publisher,
    new OutboxDispatchOptions()); // A 30-second lease and a 5-second retry delay.

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
OutboxDispatchResult result = await dispatcher.DispatchAsync(connection, batchSize: 1, cancellationToken);
```

Store an incoming delivery before you acknowledge its transport, then process it in a separate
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
InboxProcessingResult processed = await processor.ProcessAsync(
    step, "billing", new InvoiceHandler(decodeInvoice), batchSize: 1, cancellationToken);
await step.CommitAsync(CancellationToken.None);

public sealed class InvoiceHandler(Func<IncomingMessage, (Guid Id, decimal Amount)> decode)
    : IInboxHandler<Billing>
{
    public Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        var invoice = decode(delivery.Message); // your admission and decoding
        return delivery.Transaction.Connection!.ExecuteAsync(new CommandDefinition(
            "INSERT INTO billing.invoices (id, amount) VALUES (@Id, @Amount)",
            new { invoice.Id, invoice.Amount }, delivery.Transaction,
            cancellationToken: cancellationToken));
    }
}
```

Commit the step when a result returns. When it throws, dispose the transaction, which rolls it back.

## With EF

Begin the transaction through the context and pass `GetDbTransaction()`, as the
[enqueue example](../docs/outbox.md#enqueue) shows. Open the dispatcher's connection through a fresh context
with
[`OpenDispatchConnectionAsync`](../Gloaming.Messaging.EntityFrameworkCore/README.md#transactions-from-the-context).

For inbox processing, begin a ReadCommitted transaction on the same context that the
`EfInboxHandler<TContext>` saves. This example uses the
[`RenderExportHandler`](../samples/Delivery/Rendering/RenderExportHandler.cs) of the Delivery sample:

```csharp
var processor = new PostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, retryDelay: TimeSpan.FromSeconds(1));
await using var transaction = await renderDatabase.Database.BeginTransactionAsync(
    System.Data.IsolationLevel.ReadCommitted, cancellationToken);
var result = await processor.ProcessAsync(
    transaction.GetDbTransaction(), RenderExportHandler.Subscription,
    new RenderExportHandler(renderDatabase), batchSize: 1, cancellationToken);
await transaction.CommitAsync(CancellationToken.None);
```

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddPostgresOutbox<TStore>(table, maxPayloadBytes)` | `IOutbox<TStore>` | Scoped |
| `AddPostgresOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddPostgresOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddPostgresOutboxBacklog<TStore>(table)` | `IOutboxBacklog<TStore>` | Scoped |
| `AddPostgresOutboxRetention<TStore>(table)` | `IOutboxRetention<TStore>` | Scoped |
| `AddPostgresInbox<TStore>(table, maxPayloadBytes)` | `IInbox<TStore>` | Scoped |
| `AddPostgresInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddPostgresInboxProcessor<TStore>(table, retryDelay)` | `IInboxProcessor<TStore>` | Scoped |
| `AddPostgresInboxBacklog<TStore>(table)` | `IInboxBacklog<TStore>` | Scoped |
| `AddPostgresInboxRetention<TStore>(table)` | `IInboxRetention<TStore>` | Scoped |
| `AddPostgresDueIntents<TStore>(table, outbox, maxPayloadBytes)` | `IDueIntents<TStore>` | Scoped |
| `AddPostgresDueIntentBacklog<TStore>(table)` | `IDueIntentBacklog<TStore>` | Scoped |
| `AddPostgresDueIntentRetention<TStore>(table)` | `IDueIntentRetention<TStore>` | Scoped |
| `AddPostgresContributionSets<TStore>(sets, contributions, maxPayloadBytes, maxExpected)` | `IContributionSets<TStore>`, over the store's registered `IOutbox` and `IDueIntents` | Scoped |
| `AddPostgresRecurringIntents<TStore>(table)` | `IRecurringIntents<TStore>`, over the store's registered `IDueIntents` | Scoped |
| `AddPostgresWorkflow<TStore, TStart, TState>(table, definition)` | `IWorkflow<TStart, TState>`, over the store's registered `IOutbox` | Scoped |
| `AddPostgresWorkflowRetention<TStore>(table)` | `IWorkflowRetention<TStore>` | Scoped |

They resolve their dependencies as the
[role contracts](../Gloaming.Messaging/README.md#role-contracts) state. Failure codes follow the
[shared code rules](../Gloaming.Messaging/README.md#failure-codes).

Each method also records its tables under `TStore`, so that
[one call](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered)
verifies the storage of everything registered.

The outbox methods for one `TStore` name one table, the inbox methods another, and the due-intent methods a
third. The `outbox` of `AddPostgresDueIntents` is the table of the outbox methods. A different one [is
refused](../Gloaming.Messaging/README.md#registration). Names are compared exactly, as PostgreSQL compares them.

## Outbox dispatch

Each claim is one statement in a short ReadCommitted transaction, whatever the [batch
size](../docs/outbox.md#the-batch-size): `FOR UPDATE SKIP LOCKED` skips locked candidates, the leases of the
claimed messages end together, and the claim commits before publication.

Each recording step completes the accepted messages with one `UPDATE` in one transaction and records each
failure with its own in another, skipping empty groups. Every `UPDATE` goes by the message ID and lease
token, so an expired lease that no successor claimed still records the outcome. Both transactions lock the
rows in the order of their message IDs, so dispatches that hold the same messages one after the other don't
deadlock.

## Outbox retention

[Retention](../docs/outbox-retention.md) deletes one batch in a single statement. It locks the batch with
`FOR UPDATE SKIP LOCKED` before it deletes, and passes a message that another transaction holds, such as
another cleaner or a dispatcher that records its outcomes. So it waits for no message and is never one side of
a deadlock over them. It still waits for a lock on the whole table.

The result counts the messages deleted in this transaction. A batch can return fewer than `batchSize`, even
zero, while eligible messages remain. It skips each message that is locked when it reaches it. Commit each
batch and repeat while the batch is full. After a short batch, try again on the next scheduled run.

A dispatcher can wait for an open batch when it records the outcome of a message that a successor has
dispatched in the meantime, and the batch deletes that message. Once the batch commits, the claim counts as
lost.

The login needs these grants:

- `USAGE` on the schema and `DELETE` on the table;
- `SELECT` on `message_id`, `route_key`, `dispatched_at`, `dead_lettered_at`, `lease_token` and `lease_until`;
- `UPDATE` on one column. PostgreSQL lets a login lock a row only when it may update one, and
  retention changes none. Grant `UPDATE (last_redriven_at)`: no publisher sends that column, and the
  table's check refuses it on a message that was never redriven.

Under row security, give the login policies for `SELECT`, `UPDATE` and `DELETE` that admit the same dispatched
messages. Otherwise a message the login can lock but cannot delete can fill a batch on every run. Without a
policy that admits rows for `UPDATE`, the call deletes nothing and returns zero. Use `WITH CHECK (false)` on
the `UPDATE` policy so the login can lock those rows but cannot change them, unless another policy allows the
change.

## Inbox intake and processing

Intake runs `INSERT … ON CONFLICT DO NOTHING`, then compares a conflicting delivery with the
stored one in a separate ReadCommitted statement, which observes a concurrent winner once it
commits. A rolled-back winner lets the contender insert, and if retention removed the winner
before the comparison, intake inserts again. Three insert-and-compare observations that see
neither a new row nor a stored one throw `System.Data.DBConcurrencyException`. Payloads compare
[as JSON values](../docs/inbox.md#intake-before-acceptance). Intakes of distinct identities never
wait for each other. A receiver that stores
[several deliveries in one transaction](../docs/inbox.md#store-several-deliveries-in-one-transaction)
still sorts them, because receivers that hold the same deliveries in crossed orders deadlock.

The processing step locks up to its batch size of eligible deliveries with one `FOR UPDATE SKIP LOCKED`
statement, ordered by available time, received time and key, and holds the row locks until the caller's
transaction ends. The handler, like an outbox publisher, receives the payload as JSONB renders it without
the whitespace that rendering adds
([payload size across a hop](../Gloaming.Messaging/README.md#payload-size-across-a-hop)).

Each delivery has a savepoint of its own, so an SQL error in one handler, also a deadlock,
takes back that delivery's work alone. PostgreSQL keeps up to 64 savepoints that wrote in memory for each
transaction, and with more of them other sessions read more slowly while the step runs. `SaveChanges` sets
a savepoint too, so with EF expect that from about 32 deliveries on. For more than one delivery, start with 10.

## Inbox retention

[Retention](../docs/inbox-retention.md) deletes one batch in a single statement. It locks the batch with
`FOR UPDATE SKIP LOCKED` before it deletes, and passes a receipt that another transaction holds, such as
another cleaner. So it waits for no receipt and is never one side of a deadlock over them. It still waits for
a lock on the whole table.

The result counts the receipts deleted in this transaction. A batch can return fewer than
`batchSize`, even zero, while eligible receipts remain. It skips each receipt that is locked
when it reaches it. Commit each batch and repeat while the batch is full. After a short batch,
try again on the next scheduled run.

An open batch holds processed receipts only, so processing, redrive and discard don't wait for it. The
intake of a delivery whose receipt the batch deletes waits until the batch ends. Once the batch commits, the
delivery is queued again.

The login needs these grants:

- `USAGE` on the schema and `DELETE` on the table;
- `SELECT` on `subscription_key`, `producer_key`, `message_id`, `processed_at` and `dead_lettered_at`;
- `UPDATE` on one column. PostgreSQL lets a login lock a row only when it may update one, and
  retention changes none. Grant `UPDATE (last_redriven_at)`: no processor or handler reads that column, and
  the table's check refuses a change of it on a delivery that was never redriven.

Under row security, give the login policies for `SELECT`, `UPDATE` and `DELETE` that admit the same
processed receipts. Otherwise a receipt the login can lock but cannot delete can fill a batch
on every run. Without a policy that admits rows for `UPDATE`, the call deletes nothing and
returns zero. Use `WITH CHECK (false)` on the `UPDATE` policy so the login can lock those rows
but cannot change them, unless another policy allows the change.

## Due intents, contribution sets and recurrence

Release is one statement: a `FOR UPDATE SKIP LOCKED` read of the pending index, the `UPDATE`
that marks the rows released and the `INSERT … SELECT` that copies their envelopes into the outbox
table. The payload stays JSONB throughout.

Suppression, adding a contribution, timing out a set, and planning or stopping a recurring generation lock
their rows with `FOR UPDATE` and wait for a holder; cancelling the token ends the wait. Staging and
registration are plain inserts.

## Due-intent retention

[Retention](../docs/due-intents.md#retention) deletes one batch in a single statement. It locks the batch
with `FOR UPDATE SKIP LOCKED` before it deletes, and passes an occurrence that another transaction holds, such
as another cleaner. So it waits for no occurrence and is never one side of a deadlock over them. It still waits
for a lock on the whole table.

The result counts the occurrences deleted in this transaction. A batch can return fewer than `batchSize`, even
zero, while eligible occurrences remain. It skips each occurrence that is locked when it reaches it. Commit each
batch and repeat while the batch is full. After a short batch, try again on the next scheduled run.

An open batch holds only released and suppressed occurrences, so it leaves pending occurrences free
for release. Suppressing a visible occurrence that the batch holds or staging its key or message ID
again waits until the batch ends. Once the batch commits, suppression returns `Missing`, and the key
and message ID can be staged again.

The login needs these grants:

- `USAGE` on the schema and `DELETE` on the table;
- `SELECT` on `scope_key`, `schedule_id`, `occurrence_id` and `closed_at`;
- `UPDATE` on one column. PostgreSQL lets a login lock a row only when it may update one, and retention
  changes none. Grant `UPDATE (closed_at)`: only retention reads that column, and the table's check refuses a
  closing time on a pending occurrence.

Under row security, give the login policies for `SELECT`, `UPDATE` and `DELETE` that admit the same released
and suppressed occurrences. Otherwise an occurrence the login can lock but cannot delete can fill a batch on
every run. Without a policy that admits rows for `UPDATE`, the call deletes nothing and returns zero. Use
`WITH CHECK (false)` on the `UPDATE` policy so the login can lock those rows but cannot change them, unless
another policy allows the change.

## Workflows

`PostgresWorkflow` stores [durable continuations](../docs/workflows.md), one row per workflow with the
primary key `(workflow_type, id)`, `workflow_type` and `tenant_key` under the `C` collation, and JSONB input, state and
operations. `status` is 1 while the workflow waits for a reply, 2 when it is completed and 3 while it waits
for input. The definition's workflow type is text of at most 256 characters, like the tenant key.

### Waits

A turn reads its row with `FOR UPDATE`, so a competing turn waits until the open one's transaction
ends. A start inserts with `ON CONFLICT DO NOTHING` and waits the same way for a transaction that
has inserted its ID, or in which a reply or signal for that ID found no workflow; starts of
different workflows don't wait for each other. `lock_timeout`, the command timeout and the
cancellation token bound every wait of a workflow.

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

### The savepoint around a handler

Just before the workflow's handler runs, a turn sets the savepoint `gloaming_workflow_method`; its
first write releases it. If the handler ended the transaction and began another, released this
savepoint or an earlier one, or rolled back to an earlier one, the turn throws
`InvalidOperationException` and writes nothing. When you cancelled before that write ended, the
`InvalidOperationException` is inside the `OperationCanceledException` that you get. A handler that rolls back to
`gloaming_workflow_method` itself only discards its own writes, and the turn doesn't notice that. A
turn that throws before that write, as when its handler throws, leaves the savepoint open: roll back,
as after every operation that throws.

### Grants and row security

The runtime login needs `SELECT` and `UPDATE` on the table for replies and signals, `INSERT` as well
for starts, and `INSERT` on the outbox. A start needs `UPDATE` too, because every turn, a start
included, begins with the locking read. Row-level security covers the workflow's SQL as it covers
yours, and the `UPDATE` policy has to pass for the locking read as well: a reply or signal whose row
it hides fails with "No workflow exists". An ID that a hidden row uses is refused with
`InvalidOperationException`. A table created again starts without grants, policies and row security.

### Workflow retention

[Retention](../docs/workflows.md#retention) deletes one batch in a single statement. It locks the batch with
`FOR UPDATE SKIP LOCKED` before it deletes, and passes a workflow that another transaction holds, such as an
open turn or another cleaner. So it waits for no workflow and is never one side of a deadlock over them. It still
waits for a lock on the whole table. A turn for a workflow of an open batch waits until the batch ends.

The login needs these grants:

- `USAGE` on the schema and `DELETE` on the table;
- `SELECT` on `workflow_type`, `id`, `status` and `completed_at`;
- `UPDATE` on one column. PostgreSQL lets a login lock a row only when it may update one, and retention
  changes none. Grant `UPDATE (completed_at)`: only retention reads that column.

Under row security, give the login policies for `SELECT`, `UPDATE` and `DELETE` that admit the same completed
workflows. Otherwise a workflow the login can lock but cannot delete can fill a batch on every run. Without a
policy that admits rows for `UPDATE`, the call deletes nothing and returns zero. Use `WITH CHECK (false)` on the
`UPDATE` policy so the login can lock those rows but cannot change them, unless another policy allows the change.
A policy that reads another column, such as `tenant_key`, needs `SELECT` on that column too.

## Tenancy and row security

The optional `tenant_key` column holds the envelope's TenantKey. **The stores apply no tenant filter**: EF
mappings, ownership filters and save guards don't reach their SQL. Before you give an operator
tenant-scoped recovery on a shared table, install and verify equivalent PostgreSQL row policies under the
login that recovers, or use separate tables per tenant. A route or subscription key alone does not restrict
an inspection to one tenant.

To deploy a policy from an EF model, map the table with the mapping package and give
[that entity the policy](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md#row-security), or map
only its key and its tenant column, read-only and excluded from migrations.

Intake, processing and dead-letter reads under row security need the delivery visible to the
login. A stored delivery that is hidden makes intake of the same identity throw `DBConcurrencyException`.

Under
[`UseRls`](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
the tenant is fixed before the processing step reads a delivery: the interceptor takes the scope's
tenant when EF begins the transaction and sets it for that transaction. The step then sees one
tenant's deliveries, and a result without outcomes means that this tenant has none. The tenant can't come from
the delivery, because its row is hidden until the tenant is set.

A processor that serves several tenants therefore loops over the tenants it admits. For each one it
runs steps until one returns no outcomes, each in a new scope with that tenant initialized and in its own
transaction.

### Process several deliveries under row security

**A step has one tenant, whatever its size.** The hosted worker with [a batch size above
1](../Gloaming.Messaging.Hosting/README.md#process-several-deliveries-in-one-step) gives each delivery a
scope of its own, and the tenant has to be initialized there too, before the delivery's context joins the
step's transaction. Write a source and a join for that. `TenantTurns` is your own singleton, safe for
concurrent calls when several workers share it, that names the tenant of the next step, one after another of
those you admit:

```csharp
public sealed class TenantStepSource(
    RenderDbContext database, ITenantContextInitializer tenancy, TenantTurns turns)
    : IInboxTransactionSource<RenderDbContext>
{
    public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        tenancy.Initialize(TenantContext.ForTenant(turns.Next()));
        return new EfInboxTransactionSource<RenderDbContext>(database).BeginAsync(cancellationToken);
    }

    public void VerifyInboxStep() =>
        new EfInboxTransactionSource<RenderDbContext>(database).VerifyInboxStep();
}

public sealed class TenantDeliveryJoin(RenderDbContext database, ITenantContextInitializer tenancy)
    : IInboxTransactionJoin<RenderDbContext>
{
    public Task JoinAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        tenancy.Initialize(TenantContext.ForTenant(Admit(delivery.Message))); // your own admission
        return new EfInboxTransactionJoin<RenderDbContext>(database).JoinAsync(delivery, cancellationToken);
    }
}
```

```csharp
services.AddTenantContext();
services.AddPostgresTenantRls<RenderDbContext>();
services.AddScoped<IInboxTransactionSource<RenderDbContext>, TenantStepSource>();
services.AddScoped<IInboxTransactionJoin<RenderDbContext>, TenantDeliveryJoin>();
services.AddInboxWorker<RenderDbContext>("rendering.jobs", polling, batchSize: 10);
```

- **`UseRls` refuses a delivery whose tenant isn't the step's,** as it can be when the inbox table has no
  policy. The join throws, the whole step rolls back, and no delivery is charged. The worker logs the refusal
  and meets the delivery again, so correct the table's policy or your admission.
- **`VerifyInboxStep` passes on the check of the EF source,** so the host doesn't start when the context has a
  [retrying execution strategy](../Gloaming.Messaging.EntityFrameworkCore/README.md#retrying-execution-strategies).
- **With a batch size of 1 the worker calls no join.** The handler then runs in the step's scope, under the
  tenant that the source chose, and nothing compares it with the message's. The policy on the inbox table keeps
  other tenants' deliveries from the step. Without that policy, compare the two in the handler.
- **The handler initializes no tenant,** because its scope has one. It can still initialize the actor.
- **A tenant without deliveries costs an `IdleDelay`** before the worker asks for the next one. Let
  `TenantTurns` name the tenants that have work, or run a worker for each.
