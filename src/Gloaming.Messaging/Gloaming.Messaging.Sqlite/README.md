# Gloaming.Messaging.Sqlite

The SQLite stores for Gloaming.Messaging, on the caller's Microsoft.Data.Sqlite connection and
transaction: outbox, inbox, dead letters, retention, backlog reads, due intents, contribution sets,
recurrence and workflows, with the DDL of their tables.

## When to use it

Your module keeps its data in one SQLite database on one host, through Microsoft.Data.Sqlite, Dapper or
EF Core, and its messages must commit with its business writes. Read [the limits](#limits) first, because
SQLite has one writer per database: one dispatcher per database, releases that run one at a time, and a
running inbox handler that blocks every other writer.

## Install

```bash
dotnet add package Gloaming.Messaging.Sqlite
```

It brings `Gloaming.Messaging` and `Gloaming.StorageVerification.Sqlite`, and no EF Core, transport or
workers. It uses the base ADO.NET types and the driver of your connection, so your project references
`Microsoft.Data.Sqlite` itself.

## Example

A business write with Dapper and its message, in one transaction. The store key is any type, here
`public sealed class Billing;`:

```csharp
using Dapper;
using Gloaming.Messaging;
using Gloaming.Messaging.Sqlite;
using Microsoft.Data.Sqlite;

var outbox = new SqliteOutbox<Billing>(new StorageTable("main", "outbox"));
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = connection.BeginTransaction();
await connection.ExecuteAsync(new CommandDefinition(
    "INSERT INTO invoices (id, amount) VALUES (@Id, @Amount)",
    new { Id = invoiceId, Amount = amount }, transaction,
    cancellationToken: cancellationToken));
await outbox.EnqueueAsync(transaction, message, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Dispatch, intake and processing are as in the
[PostgreSQL examples](../Gloaming.Messaging.Postgres/README.md#without-ef), with the `Sqlite` types.

## Guides

- [The guides of the family](../README.md#guides): the contract for every database. This page adds what is
  specific to SQLite.
- [Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md): for an EF
  application, the dispatch connection and the base class of an inbox handler. Begin the transaction
  through the context and pass `GetDbTransaction()`.
- [Gloaming.Messaging.EntityFrameworkCore.Sqlite](../Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md):
  an EF application can map the tables instead of copying the DDL, and EF writes the migrations.
- [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md): workers that poll.
- [Storage verification](../../Gloaming.StorageVerification/README.md): what the check of a table reports.

## Tables

A `StorageTable(schema, name)` names one table. The schema is a database name on the
connection: `main`, `temp` or an attached database. Names are quoted with double quotes, a `"`
doubled, so they may contain any other character that `StorageTable` accepts. SQLite matches quoted names
without regard to ASCII case: `Outbox` and `outbox` are one table.

These methods of `SqliteMessagingSchema` return the DDL as text. Nothing runs it: copy the literal text
into a migration you own, such as `migrationBuilder.Sql(...)`, a DbUp script or a plain SQL file.
[Before 1.0 a release may change a table](../../../docs/compatibility.md#pre-10-versions).

| Method | Table | Indexes, named after the table |
| --- | --- | --- |
| `CreateOutboxTableSql(table)` | [Outbox](../docs/outbox.md) | `_pending`, `_dead_letters`, `_dispatched` |
| `CreateInboxTableSql(table)` | [Inbox](../docs/inbox.md) | `_pending`, `_dead_letters`, `_processed` |
| `CreateDueIntentTableSql(table)` | [Due intents](../docs/due-intents.md) | `_pending`, `_closed` |
| `CreateContributionTablesSql(sets, contributions)` | [Contribution sets](../docs/contributions.md) and their contributions | None |
| `CreateRecurringIntentTableSql(table)` | [Recurring generations](../docs/recurrence.md) | None |
| `CreateWorkflowTableSql(table)` | [Workflows](../docs/workflows.md) | None |

```csharp
Console.WriteLine(SqliteMessagingSchema.CreateOutboxTableSql(new StorageTable("main", "outbox")));
Console.WriteLine(SqliteMessagingSchema.CreateInboxTableSql(new StorageTable("main", "inbox")));
```

Each table is `STRICT`, with check constraints. All tables of a module belong in one database, because
the operations write them in one transaction. Contributions reference their set, and SQLite resolves a
foreign key inside one database, so two contribution tables with different schemas throw
`ArgumentException`.

The columns are those of the PostgreSQL tables with SQLite types:

- **IDs** (message ID, lease token, receipt ID) are lowercase `D`-format `TEXT`. Ordered as text, they sort
  as PostgreSQL sorts `uuid`. The stores find a row by this text, so the `ck_…_id_format` checks refuse a
  row whose identifiers are in any other form that has no NUL. The lease token has no check, because each
  claim replaces it. The package generates the receipt ID at intake, because SQLite has no UUID function.
- **If you read or write a table yourself,** bind an identifier as the text of `id.ToString()`.
  Microsoft.Data.Sqlite sends a `Guid` parameter in upper case. When the ID holds a letter from a to f, a
  read then finds nothing. Those checks refuse a write, and `INSERT OR IGNORE` skips the refused row without
  an error. An ID of digits only is found and written, so a test with such an ID doesn't show the mistake.
- **An identifier that can't be read,** for example in a table without those checks, throws
  `InvalidDataException`, which names the table and the column.
- **Times** are `INTEGER` Unix milliseconds from the host clock, which SQLite keeps constant within
  one statement step. A lease or a delay is rounded up to a whole millisecond, and a retention cutoff is
  rounded down. Results such as `OutboxDeadLetter.DeadLetteredAt` are UTC with whole milliseconds.
- **A due instant,** `due_at`, is `INTEGER` Unix **micro**seconds. It is the caller's value, stored
  exactly, not a clock reading.
- **The payload** is `TEXT`, checked with `json_valid` and stored minified by SQLite's `json()`.

You choose the journal mode; the DDL doesn't. Set `PRAGMA journal_mode = WAL` once on the database file, so
that readers don't wait for a committing writer. The stores are tested in WAL mode only.

## Verifying the tables

Each DDL method has a `Verify…TableAsync` method beside it, which compares the live table with this version's
DDL text and throws when something is missing or different:

```csharp
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await SqliteMessagingSchema.VerifyOutboxTableAsync(connection, outboxTable, cancellationToken);
await SqliteMessagingSchema.VerifyInboxTableAsync(connection, inboxTable, cancellationToken);
```

[Storage verification](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered) says
when to call it and has one call for everything that is registered, and it lists
[what the check reports](../../Gloaming.StorageVerification/README.md#what-a-verification-reports) and
[what it needs](../../Gloaming.StorageVerification/README.md#what-it-needs).
Messaging's tables also accept a `tenant_key` tightened to `NOT NULL`.

## Transactions

| Operation | Takes | Lock | Commits |
| --- | --- | --- | --- |
| `SqliteOutbox.EnqueueAsync` | The caller's transaction | Its insert takes the write lock | The caller |
| `SqliteOutboxDispatcher.DispatchAsync` | An open connection with no transaction on it | Begins its own `IMMEDIATE` transactions | The dispatcher, per transaction |
| `SqliteInbox.ReceiveAsync` | The caller's transaction | Its insert takes the write lock | The caller |
| `SqliteInboxProcessor.ProcessAsync` | The caller's transaction | Takes the write lock with its first statement | The caller |
| `SqliteDueIntents.StageAsync`, `SqliteContributionSets.RegisterAsync` | The caller's transaction | Its insert takes the write lock | The caller |
| `SqliteDueIntents.SuppressAsync`, `SuppressPendingAsync`, `ReleaseAsync` | The caller's transaction | Takes the write lock with its first statement, also when it finds nothing | The caller |
| `SqliteContributionSets.AddAsync`, `TimeoutAsync` | The caller's transaction | Takes the write lock with its first statement | The caller |
| `SqliteRecurringIntents.RegisterAsync` | The caller's transaction | Its insert takes the write lock | The caller |
| `SqliteRecurringIntents.PlanAsync`, `StopAsync` | The caller's transaction | Takes the write lock with its first statement | The caller |
| `SqliteWorkflow.StartAsync`, `HandleReplyAsync`, `SignalAsync` | The caller's transaction | Takes the write lock with its first statement | The caller |
| `SqliteWorkflow.ReadAsync` | The caller's transaction | Reads only | The caller |
| Dead-letter `ListAsync`, `GetAsync` | The caller's transaction | Reads only | The caller |
| Dead-letter `RedriveAsync`, `DiscardAsync` | The caller's transaction | Its update or delete takes the write lock | The caller |
| `SqliteOutboxDiagnostics.ReadBacklogAsync`, `SqliteInboxDiagnostics.ReadBacklogAsync`, `SqliteDueIntentDiagnostics.ReadBacklogAsync` | The caller's transaction | Reads only | The caller |
| `SqliteMessagingSchema.Verify…Async` | An open connection with no transaction on it | Takes no write lock on the table's database | Nobody; the method rolls it back |
| `SqliteOutboxRetention.DeleteDispatchedBatchAsync`, `SqliteInboxRetention.DeleteProcessedBatchAsync`, `SqliteDueIntentRetention.DeleteClosedBatchAsync`, `SqliteWorkflowRetention.DeleteCompletedBatchAsync` | The caller's transaction | Its delete takes the write lock | The caller |

The backlog reads and retention are static methods that need no registration. `AddSqliteOutboxBacklog`,
`AddSqliteOutboxRetention` and their `Inbox` and `DueIntent` counterparts, and
`AddSqliteWorkflowRetention`, register the same operations [as
roles](../Gloaming.Messaging/README.md#role-contracts), for code that names no database.

Microsoft.Data.Sqlite's `BeginTransaction()` and EF's `BeginTransaction` begin `IMMEDIATE`: the caller
holds the write lock from `BEGIN`. `BeginTransaction(deferred: true)` leaves the lock to the first write,
and the stores then take it themselves. SQLite transactions are serializable, so there is no isolation
level to require.

Every operation that reads before it writes takes the write lock first, so it reads the last
writer's commit and never has to upgrade a read.

An operation refuses with `InvalidOperationException`, before any SQL, a transaction that was ended through
the driver and any call beside an ambient `System.Transactions` transaction.

### How long a call waits for the write lock

A call that finds the write lock taken waits for it. The package sets no `CommandTimeout`, so the wait ends
at the default timeout of the connection, as for each of its commands. That is the connection string's
`Default Timeout`, 30 seconds unless set, until something sets `SqliteConnection.DefaultTimeout`. EF does,
when its `CommandTimeout` option is set: it writes that value to a connection that it creates or that you
pass to `UseSqlite`, so the package's commands take it too. A connection set with `SetDbConnection` keeps
its own default.

When the timeout passes, the waiting statement fails with the driver's `SqliteException`, `SQLITE_BUSY`, and
has written nothing. The call throws that exception, or, if you cancelled its token,
`OperationCanceledException` with your token and that exception inside.

**Cancelling the token doesn't end the wait**, because the driver waits synchronously. When the lock is
released before the timeout passes, a cancelled call does this:

| Waiting call | The lock is released |
| --- | --- |
| `DispatchAsync` that waits to claim, `ProcessAsync` | It throws `OperationCanceledException` |
| `EfInboxTransactionSource<TContext>` | It returns the transaction, and the processing step throws `OperationCanceledException` |
| `ReleaseAsync` | The cancellation no longer stops it, because it doesn't pass the token on once it has the lock: it releases the batch and returns the IDs |
| Any other operation | It goes on to its next statement that takes the token, which throws `OperationCanceledException`. With none left, the cancellation doesn't stop it, as with an enqueue, `RedriveAsync`, `DiscardAsync` or a retention batch |

So a call can return normally although its token was cancelled while it waited. Go by the result, not by the
token. A worker that is stopped while it waits to claim or to begin a step ends without an error.

**After `OperationCanceledException`, roll the transaction back.** A call that writes with several statements can
be cancelled between them, and your transaction then holds the first ones: `SuppressPendingAsync`, `PlanAsync`,
`StopAsync`, every contribution-set operation and a workflow's turn. After a processing step it can hold what the
handler wrote. Every other call on your transaction has written nothing. Read the inner exception,
if there is one, before you repeat the call: it can be an unrelated error that arrived after the
cancellation.

A dispatcher that waits to record the outcome of a publication doesn't take the token at all. When the lock
is released, it resumes the attempt: it records the outcome, or counts the message in `ClaimsLost` if its
lease token no longer matches, for example because a successor claimed the message. When the timeout passes,
it throws `OutboxOutcomeNotConfirmedException`, with the driver's exception inside, and [the outcome is not
recorded](../docs/outbox-recovery.md#accounting-and-completion-faults-supervision).

### After a read in a deferred transaction

A deferred transaction that has already **read** before it calls a store cannot always get the write lock.
If another connection committed after that read, SQLite refuses to upgrade the read (`SQLITE_BUSY`,
extended code 517 `SQLITE_BUSY_SNAPSHOT`), and waiting doesn't help. Microsoft.Data.Sqlite retries it like
any busy error all the same, so the error arrives only after the connection's whole default timeout. The
operation writes nothing; retry in a new transaction. Without WAL, the caller and the other writer block
each other instead, until either of them times out.

Begin `IMMEDIATE`, or call the store before reading.

### A `COMMIT` sent as SQL text

Microsoft.Data.Sqlite does not learn of a `COMMIT` that is sent as SQL text, so the stores don't either. **An
enqueue called after one, for example, still runs. If nothing began another transaction, its message is
committed at once**, outside the transaction that you passed. Your own commit or rollback then throws
`SqliteException`, and what was written stays.

- **In an inbox handler that sends `COMMIT` and begins no other transaction,** the completion commits on
  its own, and the step then throws `InboxFailureAccountingException` because its savepoint is gone. The
  delivery is processed all the same ([handler obligations](../docs/inbox.md#what-a-handler-must-do)).
- **In a workflow's handler that sends `COMMIT` and begins no other transaction,** the turn returns, and it is
  stored outside your transaction. The workflow does not refuse the `COMMIT`, so keep to the
  [rule that a handler does not commit](../docs/workflows.md#write-the-handlers).

A `ROLLBACK` sent as SQL text is different: the driver notices it and ends its transaction. An enqueue
called after it and your own commit both throw `InvalidOperationException`, and nothing written in that
transaction is stored.

End a transaction only through the driver or EF.

## Registration

| Method | Binds | Lifetime |
| --- | --- | --- |
| `AddSqliteOutbox<TStore>(table, maxPayloadBytes)` | `IOutbox<TStore>` | Scoped |
| `AddSqliteOutboxDeadLetters<TStore>(table)` | `IOutboxDeadLetters<TStore>` | Scoped |
| `AddSqliteOutboxDispatcher<TStore, TPublisher>(table, options)` | `IOutboxDispatcher<TStore>` | Scoped |
| `AddSqliteOutboxBacklog<TStore>(table)` | `IOutboxBacklog<TStore>` | Scoped |
| `AddSqliteOutboxRetention<TStore>(table)` | `IOutboxRetention<TStore>` | Scoped |
| `AddSqliteInbox<TStore>(table, maxPayloadBytes)` | `IInbox<TStore>` | Scoped |
| `AddSqliteInboxDeadLetters<TStore>(table)` | `IInboxDeadLetters<TStore>` | Scoped |
| `AddSqliteInboxProcessor<TStore>(table, retryDelay)` | `IInboxProcessor<TStore>` | Scoped |
| `AddSqliteInboxBacklog<TStore>(table)` | `IInboxBacklog<TStore>` | Scoped |
| `AddSqliteInboxRetention<TStore>(table)` | `IInboxRetention<TStore>` | Scoped |
| `AddSqliteDueIntents<TStore>(table, outbox, maxPayloadBytes)` | `IDueIntents<TStore>` | Scoped |
| `AddSqliteDueIntentBacklog<TStore>(table)` | `IDueIntentBacklog<TStore>` | Scoped |
| `AddSqliteDueIntentRetention<TStore>(table)` | `IDueIntentRetention<TStore>` | Scoped |
| `AddSqliteContributionSets<TStore>(sets, contributions, maxPayloadBytes, maxExpected)` | `IContributionSets<TStore>`, over the store's registered `IOutbox` and `IDueIntents` | Scoped |
| `AddSqliteRecurringIntents<TStore>(table)` | `IRecurringIntents<TStore>`, over the store's registered `IDueIntents` | Scoped |
| `AddSqliteWorkflow<TStore, TStart, TState>(table, definition)` | `IWorkflow<TStart, TState>`, over the store's registered `IOutbox` | Scoped |
| `AddSqliteWorkflowRetention<TStore>(table)` | `IWorkflowRetention<TStore>` | Scoped |

They resolve their dependencies as the
[role contracts](../Gloaming.Messaging/README.md#role-contracts) state. Invalid options and route keys fail
at registration.

Each method also records its tables under `TStore`, so that
[one call](../../Gloaming.StorageVerification/README.md#verify-everything-that-is-registered)
verifies the storage of everything registered.

The outbox methods for one `TStore` name one table, the inbox methods another, and the due-intent methods a
third. The `outbox` of `AddSqliteDueIntents` is the table of the outbox methods. A different one [is
refused](../Gloaming.Messaging/README.md#registration). Names that differ only in
the case of ASCII letters are one table, as SQLite [matches them](#tables).

Keys and route names follow the [shared key rule](../Gloaming.Messaging/README.md#shared-storage-rules), and
failure codes the [failure-code rule](../Gloaming.Messaging/README.md#failure-codes). Both refuse an unpaired
UTF-16 surrogate before any SQL. Microsoft.Data.Sqlite would store it as U+FFFD, which would make two
different keys equal.

## Outbox dispatch

One `UPDATE … RETURNING` in a short `IMMEDIATE` transaction claims the oldest eligible messages, up to the
[batch size](../docs/outbox.md#the-batch-size).
The dispatcher releases the write lock before it starts publication. Each recording step
takes the lock once for the accepted messages, which one `UPDATE` completes, and once for the
failures, skipping empty groups.
After cancellation or the deadline, it can record known outcomes while other calls still run.
Each update checks the message ID and lease token. An expired lease still permits the update
until a successor claims the message.

Messages that became available in the same millisecond are claimed in the order they were written,
which for a release is the due order. SQLite documents that `VACUUM` may renumber rows, so that
order is promised only until a `VACUUM`.

## Inbox intake and processing

Intake inserts the delivery or compares it with the stored one under the write lock its insert
took, so no concurrent intake or retention can change the row between the two statements. It makes one
such attempt. Payloads compare as JSON values, as on
[every database](../docs/inbox.md#intake-before-acceptance).

The processing step takes the write lock and reads the oldest eligible deliveries of the subscription, up to
its batch size. For one after another it sets a savepoint and calls the handler. It holds the lock until the
caller's transaction ends, so it blocks every other writer until all its handlers have run and you commit. A
size above 1 saves commits, and each one waits for the disk. Keep the size small, such as 10.

## Due intents and contribution sets

A release is an `INSERT … SELECT` that copies the envelopes into the outbox table and an `UPDATE` that marks
the same rows released. The payload never leaves the database. There is no `SKIP LOCKED`: a second releaser
waits for the first one's commit and then releases what is left, so another releaser adds no throughput.

Suppression, adding a contribution and timing out a set take the write lock before they read, so a competing
call decides on what the first one committed.

## Recurrence

`SqliteRecurringIntents` stores [recurring generations](../docs/recurrence.md). It stages and suppresses
occurrences through the module's `IDueIntents<TStore>`, so register `AddSqliteDueIntents` too, with a table
in the same database.

Planning and stopping take the write lock before they read the generation, so no other writer
proceeds until the caller's transaction ends. Plan in short transactions.

## Workflows

`SqliteWorkflow` stores [durable continuations](../docs/workflows.md), one row per workflow with the
primary key `(workflow_type, id)` and `TEXT` input, state and operations checked with `json_valid`.
`status` is 1 while the workflow waits for a reply, 2 when it is completed and 3 while it waits for
input.

A turn takes the write lock before it reads its row, so no other writer proceeds until the turn's
transaction ends.

## Dead letters, retention and diagnostics

The dead-letter readers, retention and backlog diagnostics take the same arguments as on the
other databases. SQLite has no logins, grants or row security: every caller sees every row of
the table, so authorize each call in your own code. Diagnostics read the caller transaction's
snapshot, including its own uncommitted writes.

## Limits

The guarantees of the shared guides hold on SQLite, within these limits:

- **Run one dispatcher per database.** Every claim, completion and failure record is a write
  transaction on the one database lock, so dispatchers wait for each other and one can take all the work.
- **An inbox handler blocks every other writer** for as long as its step's transaction is open,
  business writes and dispatch included. A batch adds up the time of all its handlers. Keep handlers
  short.
- **Any open default transaction holds the write lock** from `BEGIN`, before it writes anything.
- **A blocked writer fails with `SQLITE_BUSY`** when the
  [default timeout of its connection](#how-long-a-call-waits-for-the-write-lock) passes, or with
  `OperationCanceledException` if you cancelled it. Cancelling doesn't end the wait.
- **A deferred transaction that read first can fail** with
  [`SQLITE_BUSY_SNAPSHOT`](#after-a-read-in-a-deferred-transaction).
- **A loop that writes can starve other writers.** SQLite queues no writers: Microsoft.Data.Sqlite 11 tries
  a busy lock again every 150 ms, and a draining dispatcher, inbox worker, releaser or retention job takes
  the lock back almost as soon as it releases it. A waiting writer can miss every gap and fail with
  `SQLITE_BUSY`. [Pause between the transactions](#pauses-for-other-writers).
- **One host.** Database time is the host clock, and SQLite's file locking needs a local file
  system.

### Pauses for other writers

This is advice, not a contract. A pause gives another writer a turn only while no transaction is open and
when it is longer than the 150 ms between two tries of the driver:

- **Outbox dispatcher.** With a batch size of 1, the default of the hosted worker, pause in the publisher,
  because no transaction is open while it runs. With a larger one, pause between the calls. Under a hosted
  worker, pause in the `IOutboxConnectionSource<TStore>`, before it opens the connection; with EF, write a
  source that pauses and then calls `EfOutboxConnectionSource<TContext>`. Start with about 200 ms every few
  seconds.
- **Inbox worker.** Pause in the `IInboxTransactionSource<TStore>`, before it begins the transaction. With
  EF, write a source that pauses and then calls `EfInboxTransactionSource<TContext>`, and that passes
  `VerifyInboxStep` on to it, so that the worker still refuses a [retrying execution
  strategy](../Gloaming.Messaging.EntityFrameworkCore/README.md#retrying-execution-strategies) at startup. A
  pause in the handler only holds the lock longer.
- **Due-intent worker.** Pause in the `IInboxTransactionSource<TStore>`, as for the inbox worker. Each round
  takes the write lock once for each scope, also when nothing is due, so raise `IdleDelay` well above its default
  of 100 ms.
- **Recurring-intent worker.** Pause in the same place. Each round takes the write lock once for each
  generation, also when nothing is planned, so raise `IdleDelay` here too, but [not beyond the time between two
  occurrences](../Gloaming.Messaging.Hosting/README.md#plan-recurring-intents).
- **Retention workers.** Pause in the same place. They delete a backlog batch after batch, and each batch takes
  the write lock.
- **Release and retention in a loop of your own.** Pause between the transactions. Start with 200 to 300 ms every two seconds. An
  empty release takes the write lock too, so don't poll in a tight loop.

The worker resolves a scoped publisher or source anew for each attempt, so keep the time of the last pause
in a static field or a singleton.
