# Due intents

This guide is for a module that sends a message at a later time. A due intent is that message, complete,
stored with the instant it becomes due. You stage it with your business change, can suppress it while it is
pending, and release what is due into the [outbox](outbox.md), which publishes it.

It needs the storage package of [PostgreSQL](../Gloaming.Messaging.Postgres/README.md) or
[SQLite](../Gloaming.Messaging.Sqlite/README.md#due-intents-and-contribution-sets); the SQL Server package
has no due intents. Nothing runs by itself: your code passes the instants and repeats the release.

## Setup

Create the table in a migration you own, from `PostgresMessagingSchema.CreateDueIntentTableSql` or its
SQLite counterpart, or from the EF mapping. It belongs in the same database as the module's outbox. Then
construct the store, or register it:

```csharp
var dueIntentTable = new StorageTable("personnel", "due_intents");
var outboxTable = new StorageTable("personnel", "outbox");

var intents = new PostgresDueIntents<Personnel>(dueIntentTable, outboxTable);

// Or, resolved as IDueIntents<Personnel>:
services.AddPostgresDueIntents<Personnel>(dueIntentTable, outboxTable);
```

On SQLite the names start with `Sqlite`, and a table's schema is `main` or an attached database. `Personnel`
is the module's [store key](../Gloaming.Messaging/README.md#role-contracts).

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

- On PostgreSQL several releasers can share a scope. An occurrence that another transaction holds is
  skipped, so an empty result doesn't prove that none is left, and releasers together keep no order. On
  SQLite they wait for the one write lock, as every other writer does
  ([limits](../Gloaming.Messaging.Sqlite/README.md#limits)).
- A stored message that no longer forms an envelope, which only other SQL can leave, is released like any
  other. The [dispatcher](outbox-recovery.md#what-is-counted) dead-letters it, so it doesn't hold up its
  scope.
- **A message ID that is already in the outbox does hold up its scope.** The release fails with the driver's
  unique violation, and the next one selects the same occurrence. This happens when a producer enqueued the
  same ID itself. Suppress the occurrence by its key, and the rest is released.
- On SQLite, a stored message ID that can't be read holds up its scope too: the release throws
  `InvalidDataException`. Only other SQL can leave one, and the table's own checks refuse nearly every such
  write.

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

- Suppression, release and retention refuse some isolation levels; the
  [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions) packages list them.
- When a database operation throws, roll the transaction back and decide again in a new one.
- A result holds only once you commit. After a lost commit response, read the current state: an occurrence
  whose release committed isn't selected again.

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

- It deletes up to `batchSize` (1 through 1000) occurrences of the exact scope that were released or
  suppressed before `closedBefore`, the earliest first. A pending occurrence is never deleted, however
  overdue.
- **A cutoff in the future isn't refused.** It deletes every closed occurrence of the scope, batch by batch.
- The cutoff is compared with the time of the release or suppression, on the database's clock, and not with
  the due instant.
- On PostgreSQL, concurrent calls can wait for each other and delete fewer, so a short batch doesn't prove
  that none is left. They can also deadlock, for example when their batch sizes or cutoffs differ:
  PostgreSQL then fails one of them, and you roll it back and repeat it.

With the row goes its protection. The key and the message ID can be staged again, so choose a cutoff older
than any retry of the transaction that staged it. `SuppressAsync` returns `Missing`.
[Recurrence](recurrence.md) plans only forward, so it doesn't stage a deleted occurrence again.

## Grants on PostgreSQL

| Login | Grants, besides `USAGE` on the schema |
| --- | --- |
| Stages, suppresses and releases | `SELECT`, `INSERT` and `UPDATE` on the due-intent table, and `INSERT` on the outbox |
| Deletes | `DELETE` on the due-intent table, and `SELECT` on its `scope_key`, `schedule_id`, `occurrence_id` and `closed_at` |

A scope isolates no tenant. To restrict which occurrences a login reaches, deploy row-level security
policies; PostgreSQL applies them before the batch limit, so hidden occurrences take no place in a batch.
