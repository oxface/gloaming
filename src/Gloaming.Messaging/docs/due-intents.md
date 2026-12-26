# Due intents

A due intent is one future message: a complete outgoing envelope stored with the instant it becomes
due. A module stages it with its business change, can suppress it while it is pending, and releases
eligible ones into its [outbox](outbox.md). The contract is `IDueIntents<TStore>` in
[`Gloaming.Messaging`](../Gloaming.Messaging/README.md);
[`Gloaming.Messaging.Postgres`](../Gloaming.Messaging.Postgres/README.md) implements it on
PostgreSQL as `PostgresDueIntents<TStore>`, and
[`Gloaming.Messaging.Sqlite`](../Gloaming.Messaging.Sqlite/README.md#due-intents-and-contribution-sets)
on SQLite as `SqliteDueIntents<TStore>`. SQL Server has no implementation.

Every operation writes at once on the transaction the caller passes, and never commits. There is no
worker or publisher: the caller supplies the due instants and release cutoffs, authorizes the scope
and repeats the release. The database's clock supplies only the time an occurrence was released or
cancelled, which [retention](#retention) compares.

## Setup

Create the table from `PostgresMessagingSchema.CreateDueIntentTableSql`, copied into a migration you
own, or from the [EF mapping](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md), in
the same database as the module's outbox. Then construct the store, or register it:

```csharp
var dueIntentTable = new StorageTable("personnel", "due_intents");
var outboxTable = new StorageTable("personnel", "outbox");

var intents = new PostgresDueIntents<Personnel>(dueIntentTable, outboxTable);

// Or, resolved as IDueIntents<Personnel>:
services.AddPostgresDueIntents<Personnel>(dueIntentTable, outboxTable);
```

On SQLite the same names start with `Sqlite`, and a table's schema is `main` or an attached
database.

`Personnel` is the module's store key, by convention its context type when it uses EF. A second
registration for the same key throws `InvalidOperationException`.

## Stage and suppress

```csharp
await using var transaction = await connection.BeginTransactionAsync(token);
// Lock and change the business row; decide the new occurrence.
await intents.SuppressAsync(transaction, previousKey, token);
await intents.StageAsync(transaction, newKey, dueAt, message, token);
await transaction.CommitAsync(token);
```

An EF caller begins the transaction through its context and passes `transaction.GetDbTransaction()`.
Its `SaveChangesAsync` writes only its own rows; the due intent is already written when the call
returns.

`DueIntentKey(scopeKey, scheduleId, occurrenceId)` names one occurrence, and is never reused for
another:

- the **scope** is what one release call selects by. It follows the
  [key rule](../Gloaming.Messaging/README.md#shared-storage-rules), is ordinal, and is independent
  of the envelope's tenant key. It grants no authority;
- the **schedule** is the consumer's source, such as a case;
- the **occurrence** is one generation of it. Rescheduling suppresses the old occurrence and stages
  a new one.

`MessageId` identifies the delivery and is separate from the key. A reused key or message ID fails
the insert with the driver's unique-violation exception; roll the transaction back.

Instants are UTC at whole microseconds. An offset or a finer fraction throws `ArgumentException`
before any SQL. Staging refuses a payload longer than the store's `maxPayloadBytes`
(1 MiB by default) with `JsonException`, also before any SQL.

| `SuppressAsync` result | Meaning |
| --- | --- |
| `Suppressed` | The occurrence was pending and is now cancelled. |
| `AlreadyCancelled` | It was already cancelled. |
| `AlreadyReleased` | Its message is in the outbox and cannot be recalled. |
| `Missing` | No visible occurrence has the key. |

`SuppressPendingAsync(transaction, scopeKey, scheduleId, maxCount, token)` cancels up to `maxCount`
pending occurrences of one schedule, earliest first, and reports whether any are left.

Both wait for a transaction that holds the row, then decide on what it committed. Neither reads the
envelope.

## Release

```csharp
await using var transaction = await connection.BeginTransactionAsync(token);
IReadOnlyList<Guid> released =
    await intents.ReleaseAsync(transaction, scope, cutoff, maxCount: 100, token);
await transaction.CommitAsync(token);
// The outbox dispatcher publishes them after this commit.
```

One database step selects up to `maxCount` pending occurrences due at or before `cutoff`, marks
them released and copies their envelopes into the outbox, ordered by due instant, schedule and
occurrence. The payload never leaves the database: it is not parsed, and the outbox's payload budget
is not applied again. `maxCount` is at least 1 and has no upper bound: a larger batch holds its
locks for longer.

On PostgreSQL `FOR UPDATE SKIP LOCKED` lets several releasers share a scope. An occurrence that
another transaction holds is skipped, so a short or empty result doesn't prove that none is left,
and there is no FIFO or fairness promise across releasers. On SQLite nothing is skipped: releasers
wait for the one write lock, and so does every other writer ([SQLite
limits](../Gloaming.Messaging.Sqlite/README.md#limits)).

A stored envelope that current admission rejects, which only another writer can leave, is released
like any other. The [dispatcher](outbox-recovery.md) then dead-letters it as
`materialization-failed`, so it never holds up its scope.

A delivery identity that the outbox already holds does hold up its scope. It fails the release with
the driver's unique-violation exception, and the same occurrence is selected again next time. Only
a producer that enqueued that `MessageId` itself can cause this. Suppress the occurrence by key, and
the rest of the scope is released.

## The receiver decides

Release proves only that the instant was reached. The receiver checks the current source state,
generation and recipient under its own concurrency protocol, for example in the delivery's
transaction:

```csharp
var due = message.Payload.Deserialize<ReminderDue>(json)!; // the staged source and generation
var row = await LockCaseAsync(transaction, message.TenantKey!, due.CaseId, cancellationToken);
if (row is null || !row.IsActive || row.OccurrenceId != due.OccurrenceId)
    return Acceptance.Stale; // suppressed, replaced or finished since staging
if (row.DueAt > now)
    return Acceptance.NotDue; // retry the same delivery later
```

`LockCaseAsync` takes the consumer's own row lock, so a change to the same case waits for the
receiver or the receiver sees the new generation. None of these types is a Gloaming API.

## Transactions and failures

- On PostgreSQL staging accepts any isolation level. Suppression, release and retention require
  ReadCommitted and throw `InvalidOperationException` otherwise, before any SQL. SQLite transactions
  are serializable, so nothing is required there. Every operation refuses an ambient
  `System.Transactions` transaction.
- When an operation throws, roll the transaction back and retry the whole decision on a new one.
  Argument and size refusals happen before any SQL, so after one the transaction is still usable.
- Results are provisional until the commit. After a lost commit response, read the current state: a
  committed `Released` row is not selected again.
- Publication after the release has the outbox's at-least-once contract.

## Retention

A released or cancelled occurrence stays in the table with its payload until you delete it. Nothing
in the library runs this. Call the operation from your own scheduled job or finite command, on a
transaction the job begins and commits, and repeat it while a batch comes back full:

```csharp
int deleted;
do
{
    await using var transaction = await connection.BeginTransactionAsync(token);
    deleted = await PostgresDueIntentRetention.DeleteClosedBatchAsync(
        transaction, dueIntentTable, scope, closedBefore, batchSize: 500, token);
    await transaction.CommitAsync(token);
} while (deleted == 500);
```

It deletes the scope's occurrences that were released or cancelled before `closedBefore`, earliest
closed first, and returns how many. A pending occurrence is never deleted, however overdue. The
arguments follow the [outbox](outbox-retention.md) and [inbox](inbox-retention.md) retention: one
exact scope, a cutoff and a batch of 1 through 1000. There is no default age, and a cutoff in the
future is not refused: it deletes every closed occurrence of the scope.

The cutoff compares `closed_at`, which the release or cancellation sets from the database's clock, as
the dispatcher sets the outbox's `dispatched_at`. The due instant plays no part: an occurrence
released long after it was due is kept as long after its release as any other.

On PostgreSQL concurrent calls can select the same rows, wait and delete fewer, so a short batch
doesn't prove that none is left. Calls with different batch sizes can also deadlock. PostgreSQL then
fails one of them; roll it back and retry the batch. On SQLite calls run one after another.

Deleting an occurrence ends the protection its row gave:

- its key and message ID can be staged again. Choose a `closedBefore` older than any retry of the
  transaction that staged it;
- `SuppressAsync` returns `Missing` instead of `AlreadyReleased` or `AlreadyCancelled`.

[Recurrence](recurrence.md) plans only
forward from its own row, so it does not stage a deleted occurrence again.

## Operations

The grants and row security here are PostgreSQL's; SQLite has neither.

A releaser needs schema `USAGE`, `SELECT`, `INSERT` and `UPDATE` on the due-intent table and
`INSERT` on the outbox. Scope parameters do not isolate tenants. To restrict which occurrences a
login can reach, deploy row-level security policies; PostgreSQL applies them before the batch limit,
so hidden occurrences take no slot.

The login that runs [retention](#retention) needs schema `USAGE`, `DELETE` on the due-intent table,
and `SELECT` on its `scope_key`, `schedule_id`, `occurrence_id` and `closed_at` columns. A releaser
needs no `DELETE`. The table's DDL has a partial index over released and cancelled occurrences in
deletion order, so selecting a batch reads neither the pending backlog nor newer history. Deleting
the selected rows can still scan the table when the batch is large for it.

Before 1.0 a release may change the table without reading rows stored by an earlier version; you
decide whether to migrate, drain or discard them.

Calendars belong to optional [recurrence](recurrence.md), which stages
into this contract. [Contribution sets](contributions.md) use it for their timeout signal.

The [shared behaviour suite](../tests/Behaviour/Storage/DueIntentBehaviour.cs) states the contract,
with its [races](../tests/Behaviour/Storage/SchedulingCompetitionBehaviour.cs), and runs through
[plain Npgsql](../tests/MessagingPostgres.Tests/Behaviour.cs) and
[plain Microsoft.Data.Sqlite](../tests/MessagingSqlite.Tests/SqliteDueIntentTests.cs). The release
plan, row security and isolation have their own
[PostgreSQL tests](../tests/MessagingPostgres.Tests/PostgresSchedulingTests.cs).
An EF context's use is proven on
[PostgreSQL](../tests/MessagingPostgres.Tests/EfContextDueIntentTests.cs) and
[SQLite](../tests/MessagingSqlite.Tests/EfContextSchedulingTests.cs).
