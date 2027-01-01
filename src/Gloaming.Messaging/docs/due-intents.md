# Due intents

This guide is for a module that sends a message at a later time. A due intent is that message, complete,
stored with the instant it becomes due. You stage it with your business change, can suppress it while it is
pending, and release what is due into the [outbox](outbox.md), which publishes it.

It needs the storage package of [PostgreSQL](../Gloaming.Messaging.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#due-intents) or
[SQLite](../Gloaming.Messaging.Sqlite/README.md#due-intents-and-contribution-sets). Nothing runs by itself:
your code passes the instants, and repeats the release or registers the [hosted
worker](#release-in-a-hosted-worker) that does.

## Setup

Create the table in a migration you own, from `PostgresMessagingSchema.CreateDueIntentTableSql` or its
SQL Server or SQLite counterpart, or from the EF mapping. It belongs in the same database as the module's
outbox. Then construct the store, or register it:

```csharp
var dueIntentTable = new StorageTable("personnel", "due_intents");
var outboxTable = new StorageTable("personnel", "outbox");

var intents = new PostgresDueIntents<Personnel>(dueIntentTable, outboxTable);

// Or, resolved as IDueIntents<Personnel>:
services.AddPostgresDueIntents<Personnel>(dueIntentTable, outboxTable);
```

Name the outbox table that the module's outbox, dispatcher and dead letters name. A registration with
another one [is refused](../Gloaming.Messaging/README.md#registration), because the module's dispatcher would
never see the released messages.

On SQL Server the names start with `SqlServer`. On SQLite they start with `Sqlite`, and a table's schema is
`main` or an attached database. `Personnel` is the module's
[store key](../Gloaming.Messaging/README.md#role-contracts).

## Stage and suppress

```csharp
await using var transaction = await connection.BeginTransactionAsync(token);
// Lock and change the business row; decide the new occurrence.
await intents.SuppressAsync(transaction, previousKey, token);
await intents.StageAsync(transaction, newKey, dueAt, message, token);
await transaction.CommitAsync(token);
```

Every operation writes at once on your transaction, and never commits. An EF caller passes
`GetDbTransaction()` of its context's transaction.

`DueIntentKey(scopeKey, scheduleId, occurrenceId)` names one occurrence, and is never used for another:

- the **scope** is what one release call selects by. It follows the [key
  rule](../Gloaming.Messaging/README.md#shared-storage-rules), is compared exactly, and has nothing to do
  with the message's tenant key. It grants no authority;
- the **schedule** is your source, such as a case;
- the **occurrence** is one version of it. To reschedule, suppress the old occurrence and stage a new one.

The message ID is separate from the key. A key or a message ID that is in the table already fails with the
driver's unique violation; roll the transaction back.

Instants are UTC at whole microseconds; another offset or a finer fraction throws `ArgumentException`. A
payload over the [budget](../Gloaming.Messaging/README.md#payload-admission) throws `JsonException`. Both
happen before any SQL, so the transaction is still usable.

| `SuppressAsync` result | Meaning |
| --- | --- |
| `Suppressed` | The occurrence was pending and is now suppressed. |
| `AlreadySuppressed` | It was already suppressed. |
| `AlreadyReleased` | Its message is in the outbox and can't be recalled. |
| `Missing` | No visible occurrence has the key. |

`SuppressPendingAsync(transaction, scopeKey, scheduleId, maxCount, token)` suppresses up to `maxCount`
pending occurrences of one schedule, the earliest first, and reports in `MoreWork` whether any are left.
**Where PostgreSQL's row policies let a login read pending occurrences but not update them, it suppresses
none of those and `MoreWork` stays true**, so a loop that waits for false never ends.

Both wait for a transaction that holds the row, then decide on what it committed. Neither reads the message.

## Release

```csharp
await using var transaction = await connection.BeginTransactionAsync(token);
IReadOnlyList<Guid> released =
    await intents.ReleaseAsync(transaction, scope, cutoff, maxCount: 100, token);
await transaction.CommitAsync(token);
// The outbox dispatcher publishes them after this commit.
```

One call takes up to `maxCount` pending occurrences of the scope that are due at or before `cutoff`, copies
their messages into the outbox and marks them released, in the order of due instant, schedule and
occurrence. `maxCount` is at least 1; a larger batch holds its locks for longer. The payload never leaves
the database, and the outbox's budget isn't applied to it.

- On PostgreSQL and SQL Server several releasers can share a scope. An occurrence that another transaction
  holds is skipped, so an empty result doesn't prove that none is left, and releasers together keep no order.
  On SQLite they wait for the one write lock, as every other writer does
  ([limits](../Gloaming.Messaging.Sqlite/README.md#limits)).
- A stored message that no longer forms an envelope, which only other SQL can leave, is released like any
  other. The [dispatcher](outbox-recovery.md#what-is-counted) dead-letters it, so it doesn't hold up its
  scope.
- **A message ID that is already in the outbox does hold up its scope.** The release fails with the driver's
  unique violation, and the next one selects the same occurrence. This happens when a producer enqueued the
  same ID itself, and on SQL Server when a caller [committed after a cancelled or timed-out
  release](../Gloaming.Messaging.SqlServer/README.md#due-intents). Suppress the occurrence by its key, and the
  rest is released.
- On SQLite, a stored message ID that can't be read holds up its scope too: the release throws
  `InvalidDataException`. Only other SQL can leave one, and the table's own checks refuse nearly every such
  write.

### Release in a hosted worker

The [hosting package](../Gloaming.Messaging.Hosting/README.md#release-due-intents) has a worker that repeats the
release, so that you don't write the loop, its pauses and its shutdown yourself. On EF Core, where the context
is the store key:

```csharp
services.AddPostgresDueIntents<PersonnelDbContext>(dueIntentTable, outboxTable);
services.AddEfInboxTransactionSource<PersonnelDbContext>();
services.AddDueIntentScopes<PersonnelDbContext>(["reminders"]);
services.AddDueIntentWorker<PersonnelDbContext>(new WorkerPollingOptions(), batchSize: 100);
```

It releases what is due by the host's clock, one batch of one scope in each transaction, and comes back to a
scope until nothing in it is due. Several hosts can run it side by side. A store without an EF context registers
an `IInboxTransactionSource<TStore>` of its own, and scopes that change while the host runs come from an
`IDueIntentScopeSource<TStore>` of your own.

## The receiver decides

A release says only that the time was reached. The receiver checks whether the work is still wanted, under
its own lock, for example in the delivery's transaction:

```csharp
async Task<Acceptance> AcceptAsync(
    DbTransaction transaction, IncomingMessage message, DateTimeOffset now, CancellationToken cancellationToken)
{
    var due = message.Payload.Deserialize<ReminderDue>(json)!; // the staged source and generation
    var row = await LockCaseAsync(transaction, message.TenantKey!, due.CaseId, cancellationToken);
    if (row is null || !row.IsActive || row.OccurrenceId != due.OccurrenceId)
        return Acceptance.Stale; // suppressed, replaced or finished since staging
    if (row.DueAt > now)
        return Acceptance.NotDue; // retry the same delivery later

    await RemindAsync(transaction, row, cancellationToken); // your work, on the same transaction
    return Acceptance.Accepted;
}
```

`LockCaseAsync` takes your own row lock, so a change to the same case waits for the receiver, or the
receiver sees the new occurrence. The methods, `Acceptance` and `ReminderDue` are yours.

## Transactions and failures

- Suppression, release, the backlog read and retention refuse some isolation levels; the
  [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation),
  [SQL Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions) packages list them.
- When a database operation throws, roll the transaction back and decide again in a new one.
- A result holds only once you commit. After a lost commit response, read the current state: an occurrence
  whose release committed isn't selected again.

## Backlog

One read counts the pending occurrences of every scope, for a health check or a gauge. It changes nothing:

```csharp
services.AddPostgresDueIntentBacklog<Personnel>(dueIntentTable);

// Elsewhere, with an injected IDueIntentBacklog<Personnel>:
DueIntentBacklogSnapshot backlog = await dueIntentBacklog.ReadBacklogAsync(transaction, token);
```

Without a registration, call `PostgresDueIntentDiagnostics.ReadBacklogAsync(transaction, table, token)` or its
SQL Server or SQLite counterpart. `ObservedAt` is the one database time that every row is compared with, and
`Scopes` has an entry for each scope with a pending occurrence:

| Property | Meaning |
| --- | --- |
| `ScopeKey` | The scope |
| `Pending` | Neither released nor suppressed, however far in the future |
| `Late` | The pending ones whose due instant has come. Some are normal between two releases |
| `OldestDueAt` | The earliest due instant of the pending ones, which can be in the future |

- **A scope without pending occurrences has no entry.** Read a missing one as zero.
- `Late` compares with the database's clock, but a release takes those due by the instant that you pass to
  it. The two can differ.
- The read counts all pending occurrences of the table, not only the late ones. While they are few beside the
  closed ones, the index on them lets the database pass over the closed ones. With many pending ones, or
  another plan, it can read the whole table, the retained history included.
- On SQL Server with `READ_COMMITTED_SNAPSHOT` off, the counts can mix states: some of the changes made
  during the read can be counted and others not, so [don't alert on one
  reading](../Gloaming.Messaging.SqlServer/README.md#row-versioning-timeouts-and-counts).
- The read returns every scope and takes none, so authorize that in your own code. Give monitoring a
  transaction of its own, because the read sees your uncommitted writes. The other [advice for the
  outbox](outbox-observability.md#health-checks-and-gauges) applies here as well.

## Retention

A released or suppressed occurrence stays in the table, with its payload, until you delete it. Nothing
deletes it by itself, and there is no default age. Call the operation from a scheduled job of your own, and
repeat it while a batch comes back full:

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

For a job that names no database and no table, register the call with
`AddPostgresDueIntentRetention<TStore>(table)`, or its `AddSqlServer` or `AddSqlite` counterpart, and take
`IDueIntentRetention<TStore>`. The
[hosted retention worker](../Gloaming.Messaging.Hosting/README.md#delete-finished-rows) repeats that role for the
scopes that you list, each with its period.

- A batch takes at most `batchSize` (1 through 1000) occurrences of the exact scope that were released or
  suppressed before `closedBefore`, the earliest closed first. PostgreSQL and SQL Server skip those that they
  can't lock. A pending occurrence is never deleted, however overdue.
- **A cutoff in the future isn't refused.** It makes every closed occurrence of the scope eligible for
  deletion.
- The cutoff is compared with the time of the release or suppression, on the database's clock, and not with
  the due instant.
- The result counts the rows deleted in your transaction. On PostgreSQL and SQL Server a batch can skip locked
  occurrences and return fewer than `batchSize`, even zero, while eligible ones remain. Commit each batch and
  repeat while the batch is full. After a short batch, try again on the next scheduled run. See what can make
  it wait on
  [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#due-intent-retention),
  [SQL Server](../Gloaming.Messaging.SqlServer/README.md#due-intents) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#pauses-for-other-writers).

With the row goes its protection. The key and the message ID can be staged again, so choose a cutoff older
than any retry of the transaction that staged it. `SuppressAsync` returns `Missing`.
[Recurrence](recurrence.md) plans only forward, so it doesn't stage a deleted occurrence again.

## Grants on PostgreSQL

| Login | Grants, besides `USAGE` on the schema |
| --- | --- |
| Stages, suppresses and releases | `SELECT`, `INSERT` and `UPDATE` on the due-intent table, and `INSERT` on the outbox |
| Reads the [backlog](#backlog) | `SELECT` on `scope_key`, `state` and `due_at` of the due-intent table |
| Deletes | `DELETE` on the due-intent table, `SELECT` on its `scope_key`, `schedule_id`, `occurrence_id` and `closed_at`, and `UPDATE` on one column, such as `closed_at`, to lock rows |

A scope isolates no tenant. To restrict which occurrences a login reaches, deploy row-level security
policies. PostgreSQL applies those for `SELECT` and `UPDATE` before the batch limit, so occurrences that they
hide take no place in a batch.

Give a login that deletes [policies for `SELECT`, `UPDATE` and
`DELETE`](../Gloaming.Messaging.Postgres/README.md#due-intent-retention) that admit the same closed
occurrences: one that it can lock but not delete can fill a batch on every run. Use `WITH CHECK (false)` on
the policy for `UPDATE`, and make sure that no other policy permits the change. Without one of the three the
call deletes nothing and returns zero.
