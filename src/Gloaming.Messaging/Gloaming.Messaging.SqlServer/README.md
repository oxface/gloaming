# Gloaming.Messaging.SqlServer

The SQL Server stores for Gloaming.Messaging, on the caller's Microsoft.Data.SqlClient connection and
transaction: outbox, inbox, dead letters, retention, backlog reads, due intents, contribution sets,
recurrence and workflows, with the DDL of their tables.

## When to use it

Your module keeps its data in SQL Server 2022 or later, through SqlClient, Dapper or EF Core, and its
messages must commit with its business writes.
Read [the differences from PostgreSQL](#differences-from-postgresql) if you know that store.

## Install

```bash
dotnet add package Gloaming.Messaging.SqlServer
```

It brings `Gloaming.Messaging`, `Gloaming.AdoNet.SqlServer` and `Gloaming.StorageVerification.SqlServer`, and no
EF Core, transport or workers. It uses the base ADO.NET types and the driver of your connection, so your
project references `Microsoft.Data.SqlClient` itself.

## Example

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

Dispatch, intake and processing are as in the
[PostgreSQL examples](../Gloaming.Messaging.Postgres/README.md#without-ef), with the `SqlServer` types.

## Guides

- [The guides of the family](../README.md#guides): the contract for every database. This page adds what is
  specific to SQL Server.
- [Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md): for an EF
  application, the dispatch connection and the base class of an inbox handler. Begin the transaction
  through the context and pass `GetDbTransaction()`.
- [Gloaming.Messaging.EntityFrameworkCore.SqlServer](../Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md):
  an EF application can map the tables instead of copying the DDL, and EF writes the migrations.
- [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md): workers that poll.
- [Storage verification](../../Gloaming.StorageVerification/README.md): what the check of a table reports.

## Tables

`SqlServerMessagingSchema.CreateOutboxTableSql(table)`, `CreateInboxTableSql(table)`,
`CreateDueIntentTableSql(table)`, `CreateContributionTablesSql(sets, contributions)`,
`CreateRecurringIntentTableSql(table)` and `CreateWorkflowTableSql(table)` return the DDL as text. Each has one
`CREATE TABLE` with its check constraints and any defaults; the contribution sets have two, and the second
table references the first. The outbox, the inbox and the due intents also have `CREATE INDEX` statements for
pending work and retention, and for dead-letter reads or message IDs, and the contributions have one for the
set. Nothing runs it: copy the literal text into a migration you own, such as
`migrationBuilder.Sql(...)`, a DbUp script or a plain SQL file. [Before 1.0 a release may change a
table](../../../docs/compatibility.md#pre-10-versions).

```csharp
Console.WriteLine(SqlServerMessagingSchema.CreateOutboxTableSql(new StorageTable("billing", "outbox")));
Console.WriteLine(SqlServerMessagingSchema.CreateInboxTableSql(new StorageTable("billing", "inbox")));
```

The schema must exist first: `CREATE SCHEMA` must be alone in its batch, so run it as its own statement or
use `migrationBuilder.EnsureSchema(...)`. Grants stay yours.

### Names

- **Quoted.** The package quotes each name in brackets with `]` doubled, so a name may contain any character
  that `StorageTable` accepts.
- **At most 128 UTF-16 code units,** as SQL Server's identifiers. Every constructor, registration method, DDL
  method and static operation rejects a longer name with an `ArgumentException` before any database work.
- **Constraints hold the table's name,** such as `pk_outbox`, `ck_outbox_lease` and `df_outbox_revision`, so
  a later migration can drop one by name. Every `]` of the table's name is a `)` in them. The table's name is
  cut where the whole would be longer than 128 UTF-16 code units, and never inside a surrogate pair.
- **Two names can clash.** SQL Server allows a constraint name once per schema, so the second `CREATE TABLE`
  fails with error 2714 when the constraint names are equal. Compare the two table names with every `]`
  read as `)`, as the database compares names. They clash if they are equal, or if they share this many of
  their first UTF-16 code units. If the cut splits a surrogate pair in both names, one fewer is enough.

  | The two tables | Shared units |
  | --- | --- |
  | Both an outbox or inbox | 102 |
  | Both a workflow table | 109 |
  | A due-intent or contribution table, and another one of these, an outbox or an inbox | 117 |
  | Both a table of contribution sets | 117 |
  | Any other two among the due-intent tables, the tables of contribution sets and those of recurring generations | 119 |
  | A workflow table, and a table of contribution sets or of recurring generations | 120 |
  | Any other two, because every table has a `pk_` name | 125 |

- **Indexes have the same names in every table:** `ix_pending`, `ix_dead_letters`, `ix_dispatched`,
  `ix_received`, `ix_processed`, `ix_closed`, `ix_message` and `ix_set`. SQL Server needs them unique only within a table.

### Keep these indexes

The statements depend on the indexes of the DDL text:

- **The outbox's pending index.** Its keys are in the claim's `ORDER BY` order; with another order every
  claim sorts the whole backlog. The claim seeks it by `available_at` with `FORCESEEK`, so every dispatch
  fails with error 8622 while the index is missing, disabled or starts with another key.
- **The inbox's `ix_pending` and its clustered index.** The processing step reads `ix_pending` by name,
  seeking `subscription_key` and `available_at`, and locks through the clustered index, whatever its name,
  seeking `received_at` and `receipt_id`. Every step fails while `ix_pending` is missing or renamed (error
  308), while either index is disabled (error 315), while there is no clustered index (error 307), or while
  either index doesn't start with those keys (error 362 or 365).
- **The key order of the inbox's `ix_pending`.** With another order the step sorts all its candidates before
  it locks one. If thousands of them are then processed or dead-lettered before the step reaches them, its
  locks can escalate to an exclusive lock on the whole table until the handler's transaction ends.
- **The included columns of the inbox's `ix_pending`.** Without them the step also looks up every entry it
  reads in the table, and with thousands of pending deliveries it can then lock the whole table.
- **The outbox's index on dispatched messages.** Retention finds its batch in it with `FORCESEEK`, so every
  call fails with error 8622 while the index is missing or disabled.
- **The inbox's `ix_processed`.** Retention reads it by name, seeking `subscription_key`, `producer_key` and
  `processed_at`. Every call fails while the index is missing or renamed (error 308), while it is disabled
  (error 315) or while it doesn't start with those keys (error 362 or 365).
- **The inbox's primary key.** Retention also seeks each receipt's primary key entry, with `FORCESEEK` and
  no index name, so every call fails with error 8622 while the key is missing or disabled.
- **The due intents' `ix_pending`, `ix_closed`, `ix_message` and clustered primary key.** A release reads
  `ix_pending` by name, seeking all four of its keys, and retention `ix_closed`, seeking `scope_key` and
  `closed_at`. Suppression, release and retention lock through the primary key, whatever its name. A call
  fails while an index that it names is missing or renamed (error 308), disabled (error 315) or doesn't start
  with those keys (error 362 or 365). A release and both suppressions fail while there is no clustered index
  (error 307), and retention while the unique index on `message_id` is missing or disabled (error 8622).
- **The contributions' `ix_set` or primary key.** Adding a contribution seeks the set's rows in one of the two,
  with `FORCESEEK` and no index name, so that it passes no other set's. It fails with error 8622 while neither
  can be used.
- **The included columns of the outbox's pending and dead-letter indexes.** The backlog read counts from
  these two indexes. Without the columns SQL Server scans the clustered index, dispatched rows included.
- **The inbox's `ix_dead_letters` and its included column.** The inbox backlog read counts dead letters from
  this index. Without the column SQL Server looks each one up in the table or scans the clustered index, and
  without the index it scans, processed rows included.

### Columns

The columns are those of the PostgreSQL tables with SQL Server types: `uniqueidentifier` IDs,
`nvarchar(max)` text for JSON, `datetimeoffset(7)` times stored in UTC from `SYSDATETIMEOFFSET()`, and
`bigint` counts. The route, subscription, producer and scope keys are `nvarchar(256)`, the length the
[shared key rule](../Gloaming.Messaging/README.md#shared-storage-rules) admits, and failure codes
`nvarchar(128)`, all under the binary collation `Latin1_General_100_BIN2`.

The inbox primary key is `NONCLUSTERED`: two 256-character keys and the message ID make a 1,040-byte entry,
over the 900 bytes SQL Server allows a clustered index key and within the 1,700 of a nonclustered one. The
inbox is clustered on `received_at` and `receipt_id` instead (`ix_received`), so intake appends to the table
in arrival order and a processing step can lock one delivery without passing others that arrived at the
same time.

The contributions' primary key is `NONCLUSTERED` for the same reason, with 1,056 bytes for two 256-character
keys and two IDs. That table is clustered on the set instead (`ix_set`), so the contributions of one set are
together.

The payload check is `ISJSON(payload, VALUE) = 1`, so the tables store every payload the
envelopes admit: a number, string or boolean as well as an object or array. The `VALUE` argument needs SQL
Server 2022 (16.x); SQL Server 2019 and earlier reject the DDL. On SQL Server 2022 the tables and the stores
work at every database compatibility level. Only the verification needs level 110.

## Verifying the tables

Each DDL method has a `Verify…TableAsync` method beside it, which compares the live table with this version's
DDL text and throws when something is missing or different:

```csharp
await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await SqlServerMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
await SqlServerMessagingSchema.VerifyInboxTableAsync(connection, inboxTable, cancellationToken);
```

[Storage verification](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered) says
when to call it and has one call for everything that is registered, and it lists
[what the check reports](../../Gloaming.StorageVerification/README.md#what-a-verification-reports) and
[what it needs](../../Gloaming.StorageVerification/README.md#what-it-needs).

On SQL Server the login needs `VIEW DEFINITION` on each table. Messaging's own rules are:

- A `tenant_key` tightened to `NOT NULL` is accepted.
- The inbox's indexes `ix_pending` and `ix_processed` must have those names, because the processing step
  names the first and retention the second. For the same reason the due intents' `ix_pending` and `ix_closed`
  must have theirs.
- A masked column is accepted, but with a mask on one such as `payload`, a worker whose login lacks
  `UNMASK` would publish or process masked data.

## Transactions and isolation

| Operation | Takes | Requires | Commits |
| --- | --- | --- | --- |
| `SqlServerOutbox.EnqueueAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerOutboxDispatcher.DispatchAsync` | An open connection with no transaction on it | Begins its own ReadCommitted transactions | The dispatcher, per transaction |
| `SqlServerInbox.ReceiveAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerInboxProcessor.ProcessAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerWorkflow.StartAsync`, `HandleReplyAsync`, `SignalAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerWorkflow.ReadAsync` | The caller's transaction | Any isolation level | The caller |
| Dead-letter `ListAsync`, `GetAsync`, `RedriveAsync`, `DiscardAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerOutboxDiagnostics.ReadBacklogAsync`, `SqlServerInboxDiagnostics.ReadBacklogAsync`, `SqlServerDueIntentDiagnostics.ReadBacklogAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerMessagingSchema.Verify…Async` | An open connection with no transaction on it | Begins its own transaction | Nobody; the method rolls it back |
| `SqlServerDueIntents.StageAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerDueIntents.SuppressAsync`, `SuppressPendingAsync`, `ReleaseAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerContributionSets.RegisterAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerContributionSets.AddAsync`, `TimeoutAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerRecurringIntents.RegisterAsync` | The caller's transaction | Any isolation level | The caller |
| `SqlServerRecurringIntents.PlanAsync`, `StopAsync` | The caller's transaction | ReadCommitted | The caller |
| `SqlServerOutboxRetention.DeleteDispatchedBatchAsync`, `SqlServerInboxRetention.DeleteProcessedBatchAsync`, `SqlServerDueIntentRetention.DeleteClosedBatchAsync`, `SqlServerWorkflowRetention.DeleteCompletedBatchAsync` | The caller's transaction | ReadCommitted | The caller |

The backlog reads and retention are static methods that need no registration. `AddSqlServerOutboxBacklog`,
`AddSqlServerOutboxRetention` and their `Inbox` and `DueIntent` counterparts, and
`AddSqlServerWorkflowRetention`, register the same operations [as
roles](../Gloaming.Messaging/README.md#role-contracts), for code that names no database.

ReadCommitted is SqlClient's and EF's default. The ReadCommitted operations reject any other
isolation level with `InvalidOperationException` before any SQL. Every operation rejects in the same way a
transaction that has ended, whose connection SqlClient clears, and any call beside an ambient
`System.Transactions` transaction.

### A transaction on the dispatch connection

The dispatcher refuses a connection that already has a transaction with
`InvalidOperationException`, and leaves that transaction and its work as they were. SqlClient
notices only a transaction begun through its API, so before each of its own transactions the
dispatcher asks the server for `@@TRANCOUNT`. That also finds one begun with `BEGIN TRANSACTION`
as SQL text or under `SET IMPLICIT_TRANSACTIONS ON`. It costs one short round trip for a dispatch
that finds no work and two or more for one that claims a message.

A publisher that leaves a transaction open on the dispatch connection makes the second check fail: the
outcome isn't recorded, and the dispatcher throws `OutboxOutcomeNotConfirmedException`.

### Row versioning, timeouts and counts

- **`READ_COMMITTED_SNAPSHOT`** can be on or off. With it on, plain reads see the last
  committed rows. With it off, SQL Server's default for a new database, plain reads (dead-letter
  reads, backlog diagnostics) can wait for other transactions' uncommitted writes to the table.
  A backlog read then locks as it goes and can mix states. `ObservedAt` is the one time that it compares
  with, but a row that another transaction moves during the read, for example from waiting to dead-lettered,
  can be counted twice or not at all. A later read can meet other changes, so don't alert on one reading and
  don't expect counts to add up exactly. With the option on, a backlog read counts one snapshot plus your
  transaction's own writes.
  Claims, processing steps and intake take their own locks either way.
- **Timeouts.** Commands set no `CommandTimeout`, so each inherits the connection string's
  `Command Timeout` (SqlClient's default is 30 seconds). EF's command timeout setting doesn't apply to
  them. Lock waits follow the session's `LOCK_TIMEOUT`.
- **Counts.** Results that depend on how many rows a statement changed take `@@ROWCOUNT` from the statement's
  own batch, in an output parameter, and not the driver's count: intake's `Queued`, completion and failure
  accounting in processing steps, failure accounting in dispatch, `RedriveAsync`, `DiscardAsync`, the
  retention counts, the count of `SuppressPendingAsync` and a workflow's start and turns. `SET NOCOUNT ON`,
  whether a pooled session kept it or the server's `user options` set it, therefore doesn't change them, and
  neither do the rows that a trigger writes or the result sets that it returns. An `INSTEAD OF` trigger
  replaces the statement, and the count is still of the rows that the statement addressed, so such a trigger
  must make the change itself. The claim and the completion of a dispatch and a release of due intents read
  the messages themselves instead of a count, from the last result set of their command, whose first column
  has a name of the package's own.
- **Parameters.** A text input parameter is declared `nvarchar(4000)`, or `nvarchar(max)` for a value longer
  than 4,000 UTF-16 code units, so a change of length within either range reuses the same declaration. For
  an outbox or inbox insert the package generates at most two combinations of text parameter declarations,
  because only the payload can be that long. For a workflow insert it generates more, because the input,
  state and operations can each be that long. The completion of a dispatch takes its message IDs as one
  `varbinary(max)`, so its text and declarations are the same for every size.

## Locking

### Claims

A claim is one command of three statements, whatever the [batch size](../docs/outbox.md#the-batch-size). The
first reads the pending index without keeping locks on the rows it passes
(`READCOMMITTEDLOCK, READPAST, ROWLOCK`), then locks each message by its key and checks it again
(`UPDLOCK, READPAST, ROWLOCK`). The second leases the locked messages in one `UPDATE`, and the third reads
them back by their keys and the new lease token. The claim holds the row locks of the messages it takes, and
of no others, until its transaction commits, whatever the number of routes it selects. It skips conflicting
row locks and can wait for page or table locks.

Each recording step groups completions in one transaction and
failures in another, skipping empty groups. The completions are one command too, in which the server updates
one message after another. An `UPDATE` of all of them at once could deadlock with the completion of another
dispatch: SQL Server keeps the lock of a row that the statement had to wait for, also when the row turns out
to be a successor's. An `UPDATE` of one message releases it, so dispatches don't deadlock over the messages
that they share, whatever the order of their outcomes. An `UPDATE` trigger on the outbox therefore fires once
for a claim, with all the claimed messages in `inserted`. It fires once more for each message that the
publisher accepted, without a row when the dispatch has lost that message.

Completion and failure accounting are each one `UPDATE` on the message ID and lease token. An `UPDATE` reads
its target rows under update locks even with `READ_COMMITTED_SNAPSHOT` on, so one that waits on a successor's
claim sees its token.

**Advice for many routes.** Give a dispatcher at most 64 routes when the backlog can grow large. A claim
normally reads the index in order and stops at the last message it takes. From 65 routes on, SQL Server
may instead read every pending row and sort those of the routes for each claim, which is slower the larger
the backlog is. More than 2,094 routes, a repeated one counted each time, are refused with
`ArgumentException` when the dispatcher is registered or constructed. SQL Server takes at most 2,100
parameters in one request, and a claim needs six beside the one that it binds for each route.

### Processing steps

A step reads the pending index and locks up to its batch size of eligible deliveries in the same way, with
one statement, and holds them until the caller's transaction ends; another step skips them. With the [indexes
of the DDL text](#keep-these-indexes), the step reads candidates one at a time in index order and keeps an
update lock on one row for each delivery that it takes, in the clustered index. It also keeps intent locks on
the table, on the pages of those rows and on the pages of deliveries it skipped because another transaction
held them. What the rest of this section says about the delivery that a step holds is true of each. An error
that ends the transaction [takes all of the step's outcomes back](#differences-from-postgresql).

**Beside an open step,** retention doesn't wait for the handler, because it reads only processed deliveries
and [passes a locked one](#intake-and-retention). For the other operations the plan decides which rows they
read, and so whether they wait. Intake, another step, and `RedriveAsync` or `DiscardAsync` for another
delivery normally don't. These two wait when they name the delivery the step holds, for example when an
operator redrives the same dead letter twice and a step has already taken it. They return `NotApplied` once
the step's transaction ends, and the step keeps its work.

After the step has written its result, an intake of the same identity waits until the caller
commits if `READ_COMMITTED_SNAPSHOT` is off.

With `MultipleActiveResultSets`, close every other result set of the transaction before a step. While one is
open, SQL Server sets no savepoint and rolls back to none: the step fails there with error 3981, and the
transaction is rolled back. A reader that a handler leaves open counts too. The step can then still report the
delivery as `Processed`, but a commit while the reader is open fails with the same error and stores nothing.

### Lock order of the inbox

An operation that finds a delivery by its identity locks the delivery's primary key entry first and its row
in the clustered index second. Two operations start elsewhere. Retention starts at `ix_processed` and
[waits for none of these locks](#intake-and-retention), so with the indexes of the DDL text its order can't
close a cycle. A processing step starts at the row, so it never asks for the primary key entry. Once the
handler has started, the step writes its result through the row it holds, and takes only these locks in the
inbox:

- It turns its update lock on the row into an exclusive one, which waits for any session that
  holds a shared lock on the row.
- It locks the row's entry in `ix_pending`.
- It adds the row's new entry to `ix_processed` or `ix_dead_letters`, or to `ix_pending` when it
  records a retry. Before that it checks the gap the entry goes into, which waits for any session
  that holds a range lock there.
- It takes the matching intent locks on the pages of that row and those entries.

A session that holds the primary key entry can therefore wait for the step, but the two cannot
deadlock over it. A session that holds a shared lock on the row or a range lock on the gap, and then waits
for the step, does deadlock with it; the last row of the [table below](#deadlocks-to-expect) is such a case.
Locks that your handler, a trigger or your own queries take are outside this rule.

### Intake and retention

Intake inserts only when no row has the identity, checked `WITH (UPDLOCK, HOLDLOCK)`. The
key-range lock makes a concurrent intake of the same identity wait for the first transaction:
it then compares with the committed row as any duplicate intake does, or inserts after a
rollback. No unique violation is raised, and the package classifies no driver error. The lock also keeps
retention from deleting the stored row before the comparison reads it.

Retention deletes one batch in a single statement, in the order the retention guides
([outbox](../docs/outbox-retention.md), [inbox](../docs/inbox-retention.md)) state. It finds the rows through
the index that holds only finished work, and locks those rows and their index entries until your transaction
ends.

- **Outbox.** Retention waits for no lock on a message's row or its entry in the index on dispatched
  messages. It takes both before it deletes (`XLOCK, READPAST, ROWLOCK`), and passes a message when another
  transaction holds one of them: another cleaner, or a dispatcher whose completion isn't committed yet. It
  goes on to the next message, the oldest first. `EnqueueAsync` and retention don't wait for each other: they
  lock different rows, and no whole page or table.
- **Inbox.** Retention waits for no lock on a receipt's row, its primary key entry or its entry in
  `ix_processed`. It takes all three before it deletes, with the same hints, and passes a receipt when
  another transaction holds one of them: another cleaner, a step whose completion isn't committed yet, an
  intake that compares a duplicate with it, or an intake of a new message whose key range ends at it. It goes
  on to the next receipt, the oldest first.

The deletion also locks the row's entry in every index that you added, and waits when another transaction
holds it. Retention can then deadlock with a transaction that reads such an index first and the row second.
It also waits for a lock on a whole page or table, such as a bulk operation of your own takes: an `INSERT`
that stores thousands of messages can lock the whole outbox.

When the rows are not in memory, SQL Server reads some hundred index entries ahead of the batch, and the
batch keeps them locked too. Only another cleaner of the same rows, which passes them, and queries of your own
read those entries.

A dispatcher waits for an open batch of outbox retention in one case: it records the outcome of a message
that a successor has dispatched in the meantime, and the batch deletes that message. Once the batch commits,
the claim counts as lost.

An intake, `RedriveAsync` or `DiscardAsync` that needs a receipt of an open batch waits for the batch, and
so does an intake of a new message whose key range ends at one. The batch can also keep a lock on the row of
a receipt that it passed, and `RedriveAsync` or `DiscardAsync` then waits for it. With `READ_COMMITTED_SNAPSHOT` off, `GetAsync` waits in both
cases, and the intake of a duplicate waits for a passed receipt too. Commit each batch in a transaction of
its own, so that they wait no longer than one batch takes.

**How often to call retention.** The result counts the rows deleted in this transaction. A batch can return
fewer than `batchSize`, even zero, while eligible rows remain. It skips each row that is locked when it
reaches it. Commit each batch and repeat while the batch is full. After a short batch, try again on the next
scheduled run. A loop that goes on until the table holds no old row would pass the same rows again and
again while a long transaction holds them. This loop is for the inbox; one for the outbox differs only in the
call.

```csharp
int deleted;
do
{
    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
    deleted = await SqlServerInboxRetention.DeleteProcessedBatchAsync(
        transaction, inboxTable, "rendering.jobs", "exports", processedBefore,
        batchSize: 500, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
} while (deleted == 500);
```

### Deadlocks to expect

SQL Server ends one side of a deadlock with error 1205 and rolls its transaction back, so nothing is half
done. Run it again with your own policy. An enqueue, an intake and retention throw the driver's
`SqlException`, and nothing retries or logs it. Retention is safe to repeat.

**Distinct intakes, and distinct workflow starts.** A key-range lock covers the gap in the key order, and it
stays until the caller's transaction ends. An intake or a start therefore waits for another transaction's
open one in the same gap, also when the identities differ. Two transactions that each take one and then a
second in the gap the other holds deadlock. Other locks a transaction holds, such as its business writes,
can close the same cycle. Start one workflow per transaction. Take one intake per transaction, or several
[in the order of the inbox's key](../docs/inbox.md#store-several-deliveries-in-one-transaction):
transactions that all follow it queue for each other instead. Keep the transaction short.

**Your own bulk copy into the outbox.** `SqlBulkCopy` can lock whole pages exclusively, not only the rows it
inserts, and does so from some hundred rows. An enqueue or a retention batch that needs such a page waits
for the copy's transaction. The copy can deadlock with every transaction that has locked rows on several
pages of the outbox: retention, a transaction with several enqueues or another bulk insert.

**`RedriveAsync` and `DiscardAsync`.** They change a row before the row's entry in `ix_dead_letters`. An
operation that locks the two in the other order, as `ListAsync` does, can deadlock with them. They can also
deadlock with an open processing step when their transaction already read the dead letters under
`SERIALIZABLE`: the read's locks stay until the transaction ends, so the step waits for them while the
redrive or discard waits for the step. To avoid that one, read in a transaction of its own.

Retention [waits for no row](#intake-and-retention), so inbox retention is in none of these deadlocks, and
outbox retention only in the one with a bulk copy, whose page locks it waits for.
Take this table as a caution, not as a complete list:

| One side | The other side, for the same delivery or message | `READ_COMMITTED_SNAPSHOT` |
| --- | --- | --- |
| Outbox retention, or a transaction with several enqueues | `SqlBulkCopy` of your own, for any messages | On or off |
| `RedriveAsync` or `DiscardAsync`, inbox or outbox | `ListAsync` of the same role | Off |
| Inbox processing step | `GetAsync` or `ListAsync`, then `RedriveAsync` or `DiscardAsync`, in one `SERIALIZABLE` transaction | On or off |

## Due intents

`SqlServerDueIntents` implements the [due intents guide](../docs/due-intents.md). `state` is 1 while an
occurrence is pending, 2 when it is suppressed and 3 when it is released. The table is clustered on its key,
`scope_key`, `schedule_id` and `occurrence_id`.

**Suppression** reads its occurrence `WITH (UPDLOCK, ROWLOCK)`, so it waits for the transaction that holds it
and decides on what that committed, with `READ_COMMITTED_SNAPSHOT` on or off. `SuppressPendingAsync` reads
the occurrences of the schedule in the order of the key and locks all pending ones, not only those that it
suppresses, until your transaction ends. A release passes them meanwhile. Because it reads the closed ones
too, it also waits, with the snapshot on or off, for an open transaction that has staged an occurrence into
the schedule and for an open retention batch that deletes from it.

**A release** lists the due occurrences without keeping locks and locks each one's row and then its entry in
`ix_pending` (`XLOCK, READPAST, ROWLOCK`). It passes an occurrence when another transaction holds one of the
two. When only the entry is held, the row stays locked until your transaction ends, although the occurrence
isn't released; `maxCount` doesn't limit how many rows are kept that way. It locks nothing else in the table
before it marks the batch.

It then copies the messages into the outbox, where each gets a `queued_at` 100 ns after the one before it, so
that dispatch follows the order of the release. An occurrence that it passed goes out with a later release,
and so after younger ones. **A reader is enough for that:** one that keeps its locks (`REPEATABLE READ`,
`HOLDLOCK`), or, with `READ_COMMITTED_SNAPSHOT` off, any plain `SELECT` that is reading the row at that
moment. So is another release that is listing the occurrence at that moment, with the snapshot on or off: two
releases that run at once can both pass it, and it stays pending for the next one.

**When a release throws, roll the transaction back.** What a commit would store instead depends on the
failure:

- **After an error in the database**, such as a message ID that the outbox already has or a lock timeout, the
  release has undone its own writes, by a savepoint: no message is in the outbox, and the occurrences are
  pending. An insert trigger on the outbox that leaves an error number behind counts as such an error.
- **After a cancellation or a command timeout**, SQL Server runs nothing more of the release and keeps the
  transaction open, so nothing undoes a copy that was already made. **A commit can then store the messages in
  the outbox with their occurrences still pending.** They are dispatched, and every later release that selects
  one of them fails, or sends it again once the outbox row is deleted.

With `MultipleActiveResultSets`, close every other result set of the transaction before a release. SQL Server
sets no savepoint beside an open one: the release fails with error 3981, and the transaction is rolled back.

**Retention** locks an occurrence's row, its entry in `ix_closed` and its entry in the unique index on
`message_id` before it deletes any (`XLOCK, READPAST, ROWLOCK`), and passes an occurrence when another
transaction holds one of the three. It locks no pending occurrence. What
[retention can still wait for](#intake-and-retention) is the same as in the inbox.

- **Ties.** Occurrences that are due at the same instant follow the order of schedule and occurrence ID in
  which SQL Server compares `uniqueidentifier`, which is not PostgreSQL's order.
- **Deadlocks to expect.** A transaction that stages an occurrence into a schedule and then suppresses in the
  same schedule, one older occurrence or all pending ones, can deadlock with another that suppresses the
  schedule's pending ones. Suppress first, and stage afterwards. With `READ_COMMITTED_SNAPSHOT` off, a plain
  `SELECT` of your own that goes through `ix_pending` can deadlock with a batch suppression.

**Lock escalation.** From some thousand locks of one statement on one index, SQL Server can replace them with
an exclusive lock on the whole table until your transaction ends. Every other operation on the table then
waits, also a release. While another transaction holds locks in the table, SQL Server keeps the row locks.
The number isn't fixed and differs from run to run. On SQL Server 2022:

- a release locked the outbox from about 4,000 occurrences with small messages, and from 2,000 with payloads
  of 3,000 characters. It locked the due intents too from about 5,000 and 3,000. **Keep its `maxCount` at
  1,000 or less**, because a locked outbox blocks every enqueue. The number falls with the size of the
  messages;
- a batch suppression locked the due intents from about 6,000 pending occurrences in the schedule. It locks
  all of them, so a smaller `maxCount` doesn't help.

A batch of retention is too small for it.

The runtime login needs `SELECT`, `INSERT` and `UPDATE` on the table and `INSERT` on the outbox. Retention
needs `SELECT` and `DELETE` on the table, and the backlog read `SELECT`.

## Contribution sets

`SqlServerContributionSets` implements the [contribution sets guide](../docs/contributions.md) in two tables: one
row per set with the primary key `scope_key`, `work_id` and `generation_id`, and one per contribution, which
references its set. `state` is 1 while a set is open, 2 when it is completed and 3 when it timed out. The
messages and the payloads are `nvarchar(max)` with an `ISJSON` check. It stages and suppresses the timeout signal
through the module's due intents, so what is said [above](#due-intents) holds for it.

**Adding and timing out** read their set `WITH (UPDLOCK, ROWLOCK)`. A second call on the set waits until the
transaction of the first ends and decides on what that committed, with `READ_COMMITTED_SNAPSHOT` on or off. It
also waits for an open registration of the same set, where PostgreSQL finds no set. Sets don't wait for each
other. `LOCK_TIMEOUT`, the command timeout and the cancellation token bound the wait.

- **Closing a set waits for an open release** that holds the set's timeout signal, and holds the set meanwhile.
  A release locks no set, so a transaction that only releases can't deadlock with the closing call over the
  set. [Release in a transaction of its own](../docs/contributions.md#transactions-and-failures).
- **Several sets in one transaction.** Two transactions that lock the same sets in different orders can deadlock.
  Use one transaction for each, or one order everywhere.
- **When a call throws, roll the transaction back.** SQL Server keeps the transaction open after most errors. The
  closing call enqueues its notice before its other writes, so a commit could store the notice while the set
  stays open, and every later call that closes the set would then fail on the notice's ID.

The runtime login needs `SELECT`, `INSERT` and `UPDATE` on the table of the sets and on the due intents,
`SELECT` and `INSERT` on the contributions, and `INSERT` on the outbox.

## Recurrence

`SqlServerRecurringIntents` stores [recurring generations](../docs/recurrence.md), one row per generation,
clustered on its key: `scope_key`, `schedule_id` and `generation_id`. `state` is 1 while a generation is
active, 2 while it is stopping and 3 when it is stopped. `definition` and `progress` are `nvarchar(max)` with
an `ISJSON` check. It stages and suppresses occurrences through the module's due intents, so what is said
[above](#due-intents) holds for them.

**Planning and stopping** read their generation `WITH (UPDLOCK, ROWLOCK)`. A second call waits until the
transaction of the first ends and decides on what that committed, with `READ_COMMITTED_SNAPSHOT` on or off.
It also waits for an open registration of the same key, where PostgreSQL finds no generation. Generations
don't wait for each other. `LOCK_TIMEOUT`, the command timeout and the cancellation token bound the wait.

- **Stopping waits for an open release** that holds one of the generation's occurrences, and holds the
  generation meanwhile. A release locks no generation, so a transaction that only releases can't
  deadlock with the stop over the generation.
  [Release in a transaction of its own](../docs/recurrence.md#transactions-and-storage). Give a retention
  batch its own too: here a stop also waits for an open batch that deletes occurrences of its generation.
- **Several generations in one transaction.** Two transactions that plan or stop the same generations in
  different orders can deadlock. Use one transaction for each, or one order everywhere.
- **When planning throws, roll the transaction back.** SQL Server keeps the transaction open after most
  errors. A commit would store the occurrences staged before the error without the generation's progress, and
  a later plan that reaches one of them again would fail on its key. The generation can still be stopped.

The runtime login needs `SELECT`, `INSERT` and `UPDATE` on this table and on the due intents.

## Workflows

`SqlServerWorkflow` stores [durable continuations](../docs/workflows.md), one row per workflow with the
primary key `(workflow_type, id)`, `workflow_type` and `tenant_key` under the collation
`Latin1_General_100_BIN2`, and
`nvarchar(max)` input, state and operations with an `ISJSON` check. `status` is 1 while the workflow
waits for a reply, 2 when it is completed and 3 while it waits for input.

A turn reads its row `WITH (UPDLOCK, ROWLOCK)`, so a competing turn waits until the open one's
transaction ends, with `READ_COMMITTED_SNAPSHOT` on or off. `LOCK_TIMEOUT`, the command timeout and
the cancellation token bound the wait. With the snapshot off, `ReadAsync` waits for an open turn too.

A start inserts only when no row has the ID, checked `WITH (UPDLOCK, HOLDLOCK)` as intake does, with the
same [waits and deadlocks](#deadlocks-to-expect).

The runtime login needs `SELECT` and `UPDATE`, and `INSERT` to start workflows.

### Workflow retention

[Retention](../docs/workflows.md#retention) deletes one batch in a single statement and waits for no lock on a
workflow's row. It looks for the oldest with shared locks that it doesn't keep, then locks its batch
(`XLOCK, READPAST, ROWLOCK`) and deletes it. The first read passes only workflows that are locked exclusively, such
as the batch of another cleaner. An open turn that repeats a start or a reply of a completed workflow holds an
update lock, which only the second read passes. So only the rows of the batch stay locked until your transaction
ends, and a turn for one of them waits that long. So does a start of a new workflow whose key range ends at one.

The first read takes 1,000 workflows more than the batch size, to replace those that the second one passes. **When
more than 1,000 of them are in open turns, the batch gets smaller,** although other eligible workflows are free. The
deletion also locks the row's entry in every index that you added, and waits when another transaction holds it. It
waits for a lock on a whole page or table too, [as the other retention does](#intake-and-retention).

The login needs `SELECT` and `DELETE` on the table.

## Differences from PostgreSQL

- **Payload text.** The payload is stored as text: the envelope's JSON text without the
  whitespace outside its strings, which JSONB drops too. Strings, escapes and numbers are kept as
  written, so the stored text is never longer than the text the store's budget measured. Intake
  compares a stored payload with the incoming one
  [as JSON values](../docs/inbox.md#intake-before-acceptance).
- **One intake observation.** The key-range lock keeps the stored row until the comparison
  reads it, so intake makes one insert-and-compare attempt and throws
  `System.Data.DBConcurrencyException` at once if the comparison finds no row, unlike
  [PostgreSQL intake](../Gloaming.Messaging.Postgres/README.md#inbox-intake-and-processing).
- **Intake deadlocks.** Intakes of distinct identities can wait for each other and
  [deadlock](#deadlocks-to-expect). On PostgreSQL they never wait for each other.
- **Transaction-ending handler errors.** SQL Server ends the whole transaction for some errors:
  for example a deadlock, most errors inside a trigger, or most errors while `XACT_ABORT` is on.
  The savepoint is then gone, so a processing step cannot charge the failure: it throws
  [`InboxFailureAccountingException`](../docs/inbox-recovery.md#what-commits-after-a-failure),
  nothing is recorded, and a later step can take the delivery again. In a step of several the exception names
  the delivery whose handler failed, and the outcomes of the others are gone with the transaction. The hosted
  worker takes one delivery at a time after such an error. In a loop of your own, use a batch size of 1 then,
  so that the others can commit. Keep `XACT_ABORT` off in inbox handlers, and
  bound handlers that can deadlock with your own retry policy.
- **An inner transaction that a handler leaves open.** SQL Server only counts a `BEGIN TRANSACTION` that a
  handler sends as SQL text inside the step's transaction, and a commit while the count is raised stores
  nothing. A processing step therefore compares `@@TRANCOUNT` with its value before the handlers. When a
  handler left it higher, whether it returned or threw, the step throws
  [`InboxFailureAccountingException`](../docs/inbox-recovery.md#what-commits-after-a-failure): a rollback to
  the savepoint doesn't lower the count, so no failure can be recorded. Roll the transaction back; it takes
  the outcomes of the step's other deliveries along. The next step runs the handler again, so correct the
  handler. One that commits its inner transaction itself works.
- **Cancellation.** SqlClient reports a command that is cancelled while it runs as a `SqlException`, an
  `InvalidOperationException` or a cancellation without your token, depending on the moment. This
  package's operations throw `OperationCanceledException` with your token and keep SqlClient's
  exception as the inner one. An unrelated error that arrives after the cancellation is reported the
  same way, so read the inner one before you repeat the call. Statements of your own report as
  SqlClient does; for those of a handler, see
  [what a failure records](../docs/inbox-recovery.md#what-commits-after-a-failure).
- **Times.** Times keep SQL Server's 100 ns precision, where PostgreSQL keeps microseconds, but
  `SYSDATETIMEOFFSET()` advances in steps of the host clock, which can be some milliseconds. Work completed
  within one step shares a time. Retention deletes work completed strictly before its cutoff, so a cutoff
  read from the database clock just after a completion can equal that completion's time and keep the row. A
  retry delay is stored as at most 365,250 days, a thousand years, so a failure policy can park a message
  with `TimeSpan.MaxValue`. A lease that would move a time past the year 9999 fails the statement.
  Failure accounting, a redrive and a claim each read the clock once: a retry is due exactly its delay
  after `last_failed_at`, a dead letter's `dead_lettered_at` is that same time, and a redrive stores one
  time as `available_at` and `last_redriven_at`. The column defaults read it once for each column, so a
  new row's `available_at` can differ by some milliseconds from its `queued_at` or `received_at`.
- **Triggers.** A trigger of yours on an outbox, inbox, due-intent, contribution or recurrence table may write other rows,
  return result sets and fail the statement. It must leave the row that the statement changed as the statement
  wrote it, and an `INSTEAD OF` trigger must make the change itself. No result set of a trigger is read,
  neither as a message nor as a [count](#row-versioning-timeouts-and-counts).
  - **An outbox trigger that takes the lease away.** If the selected message lacks the claim's token
    after the `UPDATE`, `DispatchAsync` leaves that message out, doesn't count it, and publishes the others
    that it claimed. When the trigger takes the lease from all of them, the result has zero counts. As many
    such messages as the batch size, when they stay first and eligible, can keep a dispatcher from reaching
    later ones. PostgreSQL and SQLite also leave a message out when a trigger suppresses the update, but when
    one undoes the lease after the write, they publish the message once. The outcome is recorded if the row
    carries the claim's token when it is written. Otherwise the message counts in `ClaimsLost`.
  - **An inbox trigger that drops completion.** When an `INSTEAD OF` trigger skips the completion
    update or an `AFTER` trigger clears `processed_at`, the step still counts the delivery in `Processed`. The
    delivery stays pending, so a later step runs the handler again.
  - **A trigger that fails.** When a trigger rejects the claim and the transaction rolls back,
    `DispatchAsync` throws SQL Server's error, and every message that it would have claimed stays free. When
    a trigger rejects inbox completion, the step tries to roll back to its savepoint and record the failure.
    It counts that in `FailuresRecorded` if it succeeds. If the rollback or failure accounting fails, it throws
    `InboxFailureAccountingException`. Roll back any open transaction in that case.
  - **A trigger that updates other rows** can hold additional locks until the transaction ends. The same
    [locking rules](#claims) apply to competing claims. Outcomes wait for such locks, and a dispatch holds
    those of all its messages until it commits. Let the trigger lock rows that only its own message needs,
    or two dispatches can deadlock.
- **Row security.** SQL Server row-level security is neither supported nor tested. Reads see what the
  login's permissions allow. Restrict access with grants, and authorize every dead-letter, retention and
  diagnostics call in your own code.

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddSqlServerOutbox<TStore>(table, maxPayloadBytes)` | `IOutbox<TStore>` | Scoped |
| `AddSqlServerOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddSqlServerOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddSqlServerOutboxBacklog<TStore>(table)` | `IOutboxBacklog<TStore>` | Scoped |
| `AddSqlServerOutboxRetention<TStore>(table)` | `IOutboxRetention<TStore>` | Scoped |
| `AddSqlServerInbox<TStore>(table, maxPayloadBytes)` | `IInbox<TStore>` | Scoped |
| `AddSqlServerInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddSqlServerInboxProcessor<TStore>(table, retryDelay)` | `IInboxProcessor<TStore>` | Scoped |
| `AddSqlServerInboxBacklog<TStore>(table)` | `IInboxBacklog<TStore>` | Scoped |
| `AddSqlServerInboxRetention<TStore>(table)` | `IInboxRetention<TStore>` | Scoped |
| `AddSqlServerDueIntents<TStore>(table, outbox, maxPayloadBytes)` | `IDueIntents<TStore>` | Scoped |
| `AddSqlServerDueIntentBacklog<TStore>(table)` | `IDueIntentBacklog<TStore>` | Scoped |
| `AddSqlServerDueIntentRetention<TStore>(table)` | `IDueIntentRetention<TStore>` | Scoped |
| `AddSqlServerContributionSets<TStore>(sets, contributions, maxPayloadBytes, maxExpected)` | `IContributionSets<TStore>`, over the store's registered `IOutbox` and `IDueIntents` | Scoped |
| `AddSqlServerRecurringIntents<TStore>(table)` | `IRecurringIntents<TStore>`, over the store's registered `IDueIntents` | Scoped |
| `AddSqlServerWorkflow<TStore, TStart, TState>(table, definition)` | `IWorkflow<TStart, TState>`, over the store's registered `IOutbox` | Scoped |
| `AddSqlServerWorkflowRetention<TStore>(table)` | `IWorkflowRetention<TStore>` | Scoped |

They resolve their dependencies as the
[role contracts](../Gloaming.Messaging/README.md#role-contracts) state. Failure codes follow the
[shared code rules](../Gloaming.Messaging/README.md#failure-codes).

Each method also records its tables under `TStore`, so that
[one call](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered)
verifies the storage of everything registered.

The outbox methods for one `TStore` name one table, the inbox methods another, and the due-intent methods a
third. The `outbox` of `AddSqlServerDueIntents` is the table of the outbox methods. A different one [is
refused](../Gloaming.Messaging/README.md#registration). Names that differ only in
case or in trailing spaces count as one table. SQL Server ignores the trailing spaces in every database, and
the case where the collation does, so two tables that only a case-sensitive database tells apart are not
refused.
