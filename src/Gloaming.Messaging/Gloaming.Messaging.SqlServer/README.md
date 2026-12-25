# SQL Server messaging storage

SQL Server storage for the [outbox and inbox roles](../Gloaming.Messaging/README.md#role-contracts)
and [workflows](#workflows) over the caller's ADO.NET connection and transaction: enqueue, leased dispatch, deduplicated
intake, locked processing steps, dead letters, retention, backlog diagnostics and the tables'
DDL. The package references only `Gloaming.Messaging` and
`Gloaming.StorageVerification.SqlServer`: it uses the base ADO.NET types, and the
caller's `Microsoft.Data.SqlClient` connection supplies the driver. It references no EF,
transport, hosting or business contract. Plain SqlClient, Dapper and EF callers use the same
types. The [SQL Server suite](../tests/MessagingSqlServer.IntegrationTests/MessagingSqlServer.IntegrationTests.csproj)
proves it with Microsoft.Data.SqlClient against SQL Server 2022.

```bash
dotnet add package Gloaming.Messaging.SqlServer
```

The shared contracts are in the guides the [family README](../README.md#guides) lists, and the
setup steps follow the [PostgreSQL package](../Gloaming.Messaging.Postgres/README.md). This page
covers what SQL Server changes. An EF caller also selects
[Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md)
for the dispatch connection and the EF inbox handler base. Polling workers come from the
optional [hosting package](../Gloaming.Messaging.Hosting/README.md). Every storage package runs
one shared [storage behaviour suite](../tests/StorageBehaviour/StorageBehaviour.cs).

## Tables

`SqlServerMessagingSchema.CreateOutboxTableSql(table)` and `CreateInboxTableSql(table)` return
the DDL as text: one `CREATE TABLE` with its database-clock defaults and check constraints,
followed by three filtered `CREATE INDEX` statements for pending claims, dead-letter reads and
retention. Nothing runs it. Copy the literal text into a migration you own, such as
`migrationBuilder.Sql(...)` in an EF migration, a DbUp script or a plain SQL file. The schema
must exist first: `CREATE SCHEMA` must be alone in its batch, so run it as its own statement or
use `migrationBuilder.EnsureSchema(...)`.

```csharp
Console.WriteLine(SqlServerMessagingSchema.CreateOutboxTableSql(new StorageTable("billing", "outbox")));
Console.WriteLine(SqlServerMessagingSchema.CreateInboxTableSql(new StorageTable("billing", "inbox")));
```

Check and default constraints and the primary key take SQL Server's generated names, and the
indexes take names that are unique per table (`ix_pending`, `ix_dead_letters`, `ix_dispatched`,
or `ix_received` and `ix_processed`), so several outbox and inbox tables can share a schema.
The pending index's keys are in the claim's `ORDER BY` order; keep that order if you change the
index, or every claim sorts the whole backlog. The outbox claim seeks the index by `available_at`
with `FORCESEEK`, also when routes are selected: while the index is missing, disabled or starts
with another key, every dispatch fails with error 8622.
The inbox processing step reads `ix_pending` by name, seeking `subscription_key` and
`available_at`, and locks through the clustered index, whatever its name, seeking `received_at` and
`receipt_id`. Every step fails while `ix_pending` is missing or renamed (error 308), while either
index is disabled (error 315), while there is no clustered index (error 307), or while either
index doesn't start with those keys (error 362 or 365). Keep the included columns of `ix_pending`
too: without them the step also looks up every entry it reads in the table, and with thousands of
pending deliveries it can then lock the whole table.
The outbox's pending and dead-letter indexes include the columns of their filters, so the backlog
read counts from them; without those columns SQL Server scans the clustered index, dispatched rows
included. The suite proves the read uses both indexes.
Grants stay the consumer's.

The columns are those of the PostgreSQL tables with SQL Server types: `uniqueidentifier` ids,
`nvarchar(max)` text with an `ISJSON` check on the payload, `datetimeoffset(7)` times stored in
UTC from `SYSDATETIMEOFFSET()`, and `bigint` counts. The route, subscription and producer keys
are `nvarchar(256)`, the length the [shared key rule](../Gloaming.Messaging/README.md#shared-storage-rules)
admits, and failure codes `nvarchar(128)`, all under the binary collation
`Latin1_General_100_BIN2`. The inbox primary key is `NONCLUSTERED`: two 256-character keys and
the message id make a 1,040-byte entry, over the 900 bytes SQL Server allows a clustered index
key and within the 1,700 of a nonclustered one. The inbox is clustered on `received_at` and
`receipt_id` instead (`ix_received`), so intake appends to the table in arrival order and a
processing step can lock one delivery without passing others that arrived at the same time.

The payload check is `ISJSON(payload, VALUE) = 1`, so the tables store every payload the
envelopes admit: a number, string or boolean as well as an object or array. Without the `VALUE`
argument `ISJSON` accepts only an object or array. The argument arrived in SQL Server 2022 (16.x)
and works there at every database compatibility level; SQL Server 2019 and earlier reject the DDL.

## Verifying the tables

`SqlServerMessagingSchema.VerifyOutboxTableAsync`, `VerifyInboxTableAsync` and
`VerifyWorkflowTableAsync` compare a live table with the table that this version's DDL text creates:

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await SqlServerMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
await SqlServerMessagingSchema.VerifyInboxTableAsync(connection, inboxTable, cancellationToken);
```

Each returns when the table lacks nothing. Otherwise it throws `InvalidOperationException`, whose
message lists every difference of that table:

```text
Gloaming storage verification failed:
- outbox table billing.outbox: column last_redriven_at is missing; expected datetimeoffset(7).
- outbox table billing.outbox: index is missing: NONCLUSTERED (available_at, queued_at, message_id) INCLUDE (dead_lettered_at, dispatched_at, lease_until, route_key) WHERE ([dispatched_at] IS NULL AND [dead_lettered_at] IS NULL).
```

Gloaming calls none of them. Call them in a test that runs your migrations against a real SQL
Server, in a deployment step after the migrations, or at startup, so that a worker stops instead of
running on a table it can't use. Several replicas can verify at the same time. A verification waits
while an uncommitted migration changes its table, and not for one that changes other tables.

A missing column together with a column that is not in the DDL text usually means a rename: rename
the old column and keep its data.

The method looks in one direction, from the DDL text to the live table:

| | |
| --- | --- |
| Reported | A missing table or column; another type, length, collation, nullability or default; a missing or different primary key, check or index, including its included columns, its filter and whether it is clustered; a check that is disabled or not trusted; a disabled index; a key or unique index with `IGNORE_DUP_KEY = ON`, which drops a duplicate row instead of refusing it; a column of your own that is `NOT NULL` without a default, because the stores' inserts leave it out |
| Accepted | Your other columns, indexes and constraints, also a `rowversion` or `IDENTITY` column; other names for constraints and indexes, except the inbox's `ix_pending`, which the processing step names; a `tenant_key` tightened to `NOT NULL`; a masked column |
| Not seen | Grants, security policies, triggers, rows, and index options such as `FILLFACTOR` and compression. A unique index, check, trigger or policy can refuse a write, whether it is your own or one left from an earlier version, and the method doesn't report it; drop what a changed definition replaces. With a mask on a column such as `payload`, a login without `UNMASK` reads masked data, and a worker would publish or process that |

A column for which the DDL text states no collation is compared with the database's default
collation, whatever `tempdb` uses.

It reads the catalog, not the rows, so its cost doesn't grow with the table. It creates a temporary
table from the DDL text in a transaction that it always rolls back, and changes nothing in your
schema. The connection must have no transaction, whether begun through SqlClient or with SQL text,
also by `SET IMPLICIT_TRANSACTIONS ON`, and no ambient transaction may be current; the method
refuses them with `InvalidOperationException` and leaves the transaction as it was. Any login may
create a temporary table, but reading a table's definition needs more than `SELECT`: grant
`VIEW DEFINITION` on the table. Without it, SQL Server hides the text of checks, defaults and index
filters, and the method throws `InvalidOperationException` naming the permission instead of
comparing what it can't see. A login with no permission on a table, or with `VIEW DEFINITION`
denied, can't see that the table exists, so the method reports the table as not found. It follows no
synonym and reports one as not found too. Any other failure is SqlClient's own exception.

The database needs compatibility level 110 or higher for a verification, because it uses
`STRING_AGG … WITHIN GROUP`. Below that, it fails at once with a syntax error. The tables and the
stores work at every level.

## Identifiers

`StorageTable` keeps both names exactly as given. This package quotes each name in brackets
with `]` doubled, so names may contain any character `StorageTable` accepts. SQL Server identifiers hold at most 128
characters, so every constructor, registration method, DDL function and static operation
rejects a longer name with an `ArgumentException` before any database work.

## Transactions and isolation

| Operation | Takes | Requires | Commits |
| --- | --- | --- | --- |
| `SqlServerOutbox.EnqueueAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerOutboxDispatcher.DispatchNextAsync` | An open connection with no transaction on it | Begins its own ReadCommitted transactions | The dispatcher, per transaction |
| `SqlServerInbox.ReceiveAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerInboxProcessor.ProcessNextAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerWorkflow.StartAsync`, `HandleReplyAsync`, `SignalAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerWorkflow.ReadAsync` | The caller's transaction | Any isolation level | The caller |
| Dead-letter `ListAsync`, `GetAsync`, `RetryAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerOutboxDiagnostics.ReadBacklogAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerMessagingSchema.Verify…Async` | An open connection with no transaction on it | Begins its own transaction | Nobody; the method rolls it back |
| `SqlServerOutboxRetention.DeleteCompletedBatchAsync`, `SqlServerInboxRetention.DeleteProcessedBatchAsync` | The caller's transaction | ReadCommitted | The caller |

ReadCommitted is SqlClient's and EF's default. The ReadCommitted operations reject any other
isolation level with `InvalidOperationException` before any SQL. SqlClient clears the connection
of an ended transaction, which the operations reject with `InvalidOperationException`.

The dispatcher refuses a connection that already has a transaction with
`InvalidOperationException`, and leaves that transaction and its work as they were. SqlClient
notices only a transaction begun through its API, so before each of its own transactions the
dispatcher asks the server for `@@TRANCOUNT`. That also finds one begun with `BEGIN TRANSACTION`
as SQL text or under `SET IMPLICIT_TRANSACTIONS ON`. It costs one short round trip for a dispatch
that finds no work and two for one that claims a message. A publisher that leaves a transaction
open on the dispatch connection makes the second check fail: the outcome isn't recorded, and the
dispatcher throws `OutboxCompletionException` or `OutboxFailureAccountingException`.

The operations hold for `READ_COMMITTED_SNAPSHOT` on and off; the suite runs its
competing-writer proofs with both and the rest with it on. With it on, plain reads see the last
committed rows. With it off, SQL Server's default for a new database, plain reads (dead-letter
reads, backlog diagnostics) can wait for other transactions' uncommitted writes to the table.
Claims, processing steps and intake take their own locks either way.

Commands set no `CommandTimeout`, so each inherits the connection string's `Command Timeout`
(SqlClient's default is 30 seconds). EF's command timeout setting doesn't apply to them. Lock
waits follow the session's `LOCK_TIMEOUT`.

Results that depend on how many rows a statement changed read `@@ROWCOUNT` in the statement's
own batch, not the driver's count: intake's `Queued`, completion and failure accounting in
processing steps and dispatch, `RetryAsync` and the retention counts. `SET NOCOUNT ON`, whether
a pooled session kept it or the server's `user options` set it, and statements inside triggers
therefore don't change them.

Text parameters are declared `nvarchar(4000)`, or `nvarchar(max)` for a value longer than 4,000
characters, never with the value's own length, so values of different lengths reuse a
statement's cached plan. Only a payload can be that long, so a statement has at most two
parameter declarations.

## Locking

- **Claims** read the pending index without keeping locks on the rows they pass
  (`READCOMMITTEDLOCK, READPAST, ROWLOCK`), then lock one row by its key and check it again
  (`UPDLOCK, READPAST, ROWLOCK`), and lease it in the same `UPDATE … OUTPUT` statement, in place of
  PostgreSQL's `FOR UPDATE SKIP LOCKED … RETURNING`. Until it commits, a claim locks only the
  message it takes, whatever the size of the route selection. The suite proves it for up to 200
  routes, with statistics that make a sort look cheaper. A row that another transaction holds is
  skipped. Completion and failure accounting are each one `UPDATE` on the message ID and lease
  token, as on PostgreSQL. An `UPDATE` reads its target rows under update locks even with
  `READ_COMMITTED_SNAPSHOT` on, so one that waits on a successor's claim sees its token.
- **Large route selections** can make claims slower. A claim normally reads the index in order and
  stops at the first message it can take. With 65 or more selected routes, SQL Server may instead
  read every pending row and sort the selected ones for each claim: with 100,000 pending rows, a
  tenth of them selected, a claim took about 60 ms with 65 routes and 1 ms with 64.
- **Processing steps** read the pending index and lock one eligible delivery in the same way, and
  hold it until the caller's transaction ends; another step skips it. With the published indexes,
  the step reads candidates one at a time in index order and keeps an update lock on one row, its
  delivery's in the clustered index. It also keeps intent locks on the table, on that row's page
  and on the pages of deliveries it skipped because another transaction held them. The suite
  proves the single row lock with 10,000 pending deliveries under statistics that make other plans
  look cheaper, with an index that makes every step sort, and with 7,000 wide deliveries that
  arrived at the same time.
- **Keep the published key order of `ix_pending`.** With another order the step sorts all its
  candidates before it locks one. If thousands of them are then processed or dead-lettered before
  the step reaches them, its locks can escalate to an exclusive lock on the whole table until the
  handler's transaction ends. A test outside the suite did this with 9,000 deliveries.
- **Beside an open step,** each operation's plan decides which rows it reads, and so whether it
  waits for the handler. The suite completes intake of the same and of the preceding identity,
  another step's failure accounting, `RetryAsync` for another delivery and retention while a
  handler runs, each with `READ_COMMITTED_SNAPSHOT` on and off. Two cases are known to wait:
  - Retention can wait for the handler when SQL Server finds the processed rows through another
    index than `ix_processed`, which it did in a small table with misleading statistics.
  - `RetryAsync` waits when it names the delivery the step holds, for example when an operator
    retries the same dead letter twice and a step has already taken it. It returns `NotApplied` once
    the step's transaction ends, and the step keeps its work.

  After the step has written its result, an intake of the same identity waits until the caller
  commits if `READ_COMMITTED_SNAPSHOT` is off.
- **Lock order of the inbox.** An operation that finds a delivery by its identity locks the
  delivery's primary key entry first and its row in the clustered index second. A processing step
  starts at the row, so it never asks for the primary key entry. Once the handler has started, the
  step writes its result through the row it holds, and takes only these locks in the inbox:
  - It turns its update lock on the row into an exclusive one, which waits for any session that
    holds a shared lock on the row.
  - It locks the row's entry in `ix_pending`.
  - It adds the row's new entry to `ix_processed` or `ix_dead_letters`, or to `ix_pending` when it
    records a retry. Before that it checks the gap the entry goes into, which waits for any session
    that holds a range lock there.
  - It takes the matching intent locks on the pages of that row and those entries.

  A session that holds the primary key entry can therefore wait for the step, but the two cannot
  deadlock over it. The suite proves it with a stale `RetryAsync` and with a session that keeps the
  entry locked for the whole step, each with `READ_COMMITTED_SNAPSHOT` on and off. A session that
  holds a shared lock on the row or a range lock on the gap, and then waits for the step, does
  deadlock with it; the last row of the 1205 table below is such a case. Locks that your handler or
  your own queries take are outside this rule.
- **Intake** inserts only when no row has the identity, checked `WITH (UPDLOCK, HOLDLOCK)`. The
  key-range lock makes a concurrent intake of the same identity wait for the first transaction:
  it then compares with the committed row as any duplicate intake does, or inserts after a
  rollback. No unique
  violation is raised, and the package classifies no driver error. The lock also keeps retention
  from deleting the retained row before the comparison reads it. Intakes of identities with no
  row between them in the key order can wait for each other in the same way until one commits,
  and can deadlock (see [Differences](#differences-from-postgresql)).
- **Retention** deletes one batch in a single statement: a common table expression selects
  `TOP (@batch)` eligible rows in the order the retention guides
  ([outbox](../docs/outbox-retention.md), [inbox](../docs/inbox-retention.md)) state, and the
  `DELETE` removes them. It reads without `READPAST`, so it can wait for rows other transactions
  lock.
- **Expect error 1205 beside retention and `RetryAsync`, and retry.** Retention deletes a row before
  its primary key entry, and `RetryAsync` changes a row before its entry in `ix_dead_letters`. An
  operation that locks the same two in the other order can deadlock with them. `RetryAsync` can also
  deadlock with an open processing step when its transaction already read the dead letters under
  `SERIALIZABLE`: the read's locks stay until the transaction ends, so the step waits for them while
  the retry waits for the step. To avoid that one, read and retry in separate transactions. In every
  case SQL Server ends one of the two and rolls its transaction back, so nothing is half done; run it
  again with your own policy. Tests outside the suite produced each case:

  | One side | The other side, for the same delivery or message | `READ_COMMITTED_SNAPSHOT` |
  | --- | --- | --- |
  | Inbox retention | `RetryAsync` with a stale receipt or revision | On or off |
  | Inbox retention | Intake of a duplicate, or inbox `GetAsync` | Off |
  | `RetryAsync`, inbox or outbox | `ListAsync` of the same role | Off |
  | Inbox processing step | `GetAsync` or `ListAsync`, then `RetryAsync`, in one `SERIALIZABLE` transaction | On or off |

## Workflows

`SqlServerWorkflow` stores [durable continuations](../docs/workflows.md) in the table that
`SqlServerMessagingSchema.CreateWorkflowTableSql(table)` describes: one row per workflow with the
primary key `(workflow_type, id)`, both key texts under `Latin1_General_100_BIN2`, and
`nvarchar(max)` input, state and operations with an `ISJSON` check. `status` is 1 while the workflow
waits for a reply, 2 when it is completed and 3 while it waits for input.

A turn reads its row `WITH (UPDLOCK, ROWLOCK)`, so a competing turn waits until the open one's
transaction ends, with `READ_COMMITTED_SNAPSHOT` on or off. `LOCK_TIMEOUT`, the command timeout and
the cancellation token bound the wait. With the snapshot off, `ReadAsync` waits for an open turn too.

A start inserts only when no row has the ID, checked `WITH (UPDLOCK, HOLDLOCK)`, as
[intake](#locking) does. Its key-range lock stays until the caller's transaction ends:

- a start waits for another transaction's open start in the same key gap, also when the IDs differ;
- two transactions that each start several workflows can deadlock. SQL Server ends one with error
  1205 and rolls its transaction back. Start one workflow per transaction, or retry a 1205 failure
  with your own policy. The suite proves the deadlock.

The runtime login needs `SELECT` and `UPDATE`, and `INSERT` to start workflows.

## Differences from PostgreSQL

- **Payload text.** The payload is stored as text: the envelope's JSON text without the
  whitespace outside its strings, which JSONB drops too. Strings, escapes and numbers are kept as
  written, so the stored text is never longer than the text the store's budget measured. Intake
  compares a retained payload with the incoming one with
  [`RetainedIncoming.HasSameContent`](../docs/inbox.md#intake-before-acceptance).
- **One intake observation.** The key-range lock keeps the retained row until the comparison
  reads it, so intake makes one insert-and-compare attempt and throws
  `System.Data.DBConcurrencyException` at once if the comparison finds no row, unlike
  [PostgreSQL intake](../Gloaming.Messaging.Postgres/README.md#inbox-intake-and-processing).
- **Intake deadlocks.** The key-range locks are held until the caller's transaction ends, so
  intakes of distinct identities can deadlock: two transactions that each take an intake, then a
  second intake in the key gap the other holds, wait for each other, and SQL Server ends one
  with error 1205 and rolls its transaction back. Other locks a transaction holds, such as its
  business writes, can close the same cycle; PostgreSQL intake
  ([inbox intake](../Gloaming.Messaging.Postgres/README.md#inbox-intake-and-processing)) has no
  such wait. Take one intake per transaction and keep the transaction short, and retry
  a 1205 failure with your own policy; the package classifies no driver error. The suite proves
  the deadlock.
- **Transaction-ending handler errors.** SQL Server ends the whole transaction for some errors:
  for example a deadlock, an error inside a trigger, or most errors while `XACT_ABORT` is on.
  The savepoint is then gone, so a processing
  step cannot charge the failure: it throws
  [`InboxFailureAccountingException`](../docs/inbox-recovery.md#what-commits-after-a-failure),
  nothing is recorded, and the delivery is selected again by the next step. Keep `XACT_ABORT` off
  in inbox handlers, and bound handlers that can deadlock with your own retry policy. The suite
  proves the `XACT_ABORT` case.
- **Times.** Times keep SQL Server's 100 ns precision, where PostgreSQL keeps microseconds, but
  `SYSDATETIMEOFFSET()` advances in steps of the host clock (about 4 ms in the Linux image the
  suite runs), so work completed within one step shares a time. Retention deletes work
  completed strictly before its cutoff, so a cutoff read from the database clock just after a
  completion can equal that completion's time and keep the row. A retry delay is stored as at
  most 365,250 days, a thousand years, so a failure policy can park a message with
  `TimeSpan.MaxValue`. A lease that would move a time past the year 9999 fails the statement.
- **Triggers.** Don't add a trigger to an outbox table. The claim returns the leased row with
  `UPDATE … OUTPUT`, which SQL Server refuses with error 334 while the table has an enabled
  trigger, so every dispatch fails; PostgreSQL's `RETURNING` has no such rule. The rows a
  trigger on an inbox table writes don't change any result, because results count rows with
  `@@ROWCOUNT` ([above](#transactions-and-isolation)). The suite proves both.
- **Row security.** This package neither supports nor proves SQL Server row-level security;
  reads see what the login's permissions allow. Restrict access with grants, and authorize
  every dead-letter, retention and diagnostics call in consumer code.
- **Failure codes.** The `last_failure_code` column is `nvarchar(128)`; codes follow the
  [shared code rules](../Gloaming.Messaging/README.md#failure-codes).

## Without EF

The store key is any type, here a `public sealed class Billing;` declared by the module:

```csharp
using Gloaming.Messaging;
using Gloaming.Messaging.SqlServer;
using Microsoft.Data.SqlClient;

var outbox = new SqlServerOutbox<Billing>(new StorageTable("billing", "outbox"));

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
// Write the business change on the same transaction, for example with Dapper.
await outbox.EnqueueAsync(transaction, message, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Dispatch takes an open connection with no transaction on it, and the processing step the
caller's ReadCommitted transaction, exactly as the
[PostgreSQL examples](../Gloaming.Messaging.Postgres/README.md#without-ef) show with the
`SqlServer` types. The [plain SqlClient suite](../tests/MessagingSqlServer.IntegrationTests/SqlClientStorageTests.cs)
runs the shared behaviour suite this way, with no `DbContext` and nothing registered.

## With EF

Begin the transaction through the context so EF's transaction interceptors run, and pass
`GetDbTransaction()`; open the dispatch connection with `EfMessaging.OpenDispatchConnectionAsync`.
The [EF context suite](../tests/MessagingSqlServer.IntegrationTests/EfContextStorageTests.cs)
runs the shared behaviour suite through a SQL Server context, and the
[EF adapter tests](../tests/MessagingSqlServer.IntegrationTests/EfAdapterTests.cs) save an
`EfInboxHandler`'s tracked changes in a step begun by `EfInboxTransactionSource<TContext>`. The
[EF adapter](../Gloaming.Messaging.EntityFrameworkCore/README.md) describes the EF path.

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddSqlServerOutbox<TStore>(table, maximumPayloadBytes)` | `IOutbox<TStore>` | Scoped |
| `AddSqlServerOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddSqlServerOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddSqlServerInbox<TStore>(table, maximumPayloadBytes)` | `IInbox<TStore>` | Scoped |
| `AddSqlServerInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddSqlServerInboxProcessor<TStore>(table, retryDelay)` | `IInboxProcessor<TStore>` | Scoped |
| `AddSqlServerWorkflow<TStore, TStart, TState>(table, definition)` | `IWorkflow<TStart, TState>`, over the store's registered `IOutbox` | Scoped |

They resolve their dependencies as the
[role contracts](../Gloaming.Messaging/README.md#role-contracts) state.

Each method also records its tables under `TStore`, so that
[one call](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered)
verifies the storage of everything registered.
