# Due intents

A due intent is one future message: a complete outgoing envelope stored with the instant it becomes
due. A module stages it with its business change, can suppress it while it is pending, and releases
eligible ones into its [outbox](outbox.md). The contract is `IDueIntents<TStore>` in
[`Gloaming.Messaging`](../Gloaming.Messaging/README.md);
[`Gloaming.Messaging.Postgres`](../Gloaming.Messaging.Postgres/README.md) implements it on
PostgreSQL as `PostgresDueIntents<TStore>`. SQL Server and SQLite have no implementation.

Every operation writes at once on the transaction the caller passes, and never commits. There is no
clock, worker or publisher: the caller supplies each instant, authorizes the scope and repeats the
release.

## Setup

Create the table from `PostgresMessagingSchema.CreateDueIntentTableSql`, copied into a migration you
own, in the same database as the module's outbox. Then construct the store, or register it:

```csharp
var dueIntentTable = new StorageTable("personnel", "due_intents");
var outboxTable = new StorageTable("personnel", "outbox");

var intents = new PostgresDueIntents<Personnel>(dueIntentTable, outboxTable);

// Or, resolved as IDueIntents<Personnel>:
services.AddPostgresDueIntents<Personnel>(dueIntentTable, outboxTable);
```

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

`DueIntentKey(scopeKey, scheduleId, occurrenceId)` names one occurrence for the module's lifetime:

- the **scope** is what one release call selects by. It follows the
  [key rule](../Gloaming.Messaging/README.md#shared-storage-rules), is ordinal, and is independent
  of the envelope's tenant key. It grants no authority;
- the **schedule** is the consumer's source, such as a case;
- the **occurrence** is one generation of it. Rescheduling suppresses the old occurrence and stages
  a new one.

`MessageId` identifies the delivery and is separate from the key. A reused key or message ID fails
the insert with the driver's unique-violation exception; roll the transaction back.

Instants are UTC at whole microseconds. An offset or a finer fraction throws `ArgumentException`
before any SQL. Staging refuses a payload longer than the store's `maximumPayloadBytes`
(1 MiB by default) with `JsonException`, also before any SQL.

| `SuppressAsync` result | Meaning |
| --- | --- |
| `Suppressed` | The occurrence was pending and is now cancelled. |
| `AlreadyCancelled` | It was already cancelled. |
| `AlreadyReleased` | Its message is in the outbox and cannot be recalled. |
| `Missing` | No visible occurrence has the key. |

`SuppressPendingAsync(transaction, scopeKey, scheduleId, maximum, token)` cancels up to `maximum`
pending occurrences of one schedule, earliest first, and reports whether any are left.

Both wait for a transaction that holds the row, then decide on what it committed. Neither reads the
envelope.

## Release

```csharp
await using var transaction = await connection.BeginTransactionAsync(token);
IReadOnlyList<Guid> released =
    await intents.ReleaseAsync(transaction, scope, cutoff, maximum: 100, token);
await transaction.CommitAsync(token);
// The outbox dispatcher publishes them after this commit.
```

One statement selects up to `maximum` pending occurrences due at or before `cutoff`, marks
them released and copies their envelopes into the outbox, ordered by due instant, schedule and
occurrence. The payload never leaves the database: it is not parsed, and the outbox's payload budget
is not applied again. `maximum` is at least 1 and has no upper bound: a larger batch holds its row
locks for longer.

`FOR UPDATE SKIP LOCKED` lets several releasers share a scope. An occurrence that another
transaction holds is skipped, so a short or empty result doesn't prove that none is left, and there
is no FIFO or fairness promise across releasers.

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

- Staging accepts any isolation level. Suppression and release require ReadCommitted and throw
  `InvalidOperationException` otherwise, before any SQL. Every operation refuses an ambient
  `System.Transactions` transaction.
- When an operation throws, roll the transaction back and retry the whole decision on a new one.
  Argument and size refusals happen before any SQL, so after one the transaction is still usable.
- Results are provisional until the commit. After a lost commit response, read the current state: a
  committed `Released` row is not selected again.
- Publication after the release has the outbox's at-least-once contract.

## Operations

A releaser needs schema `USAGE`, `SELECT`, `INSERT` and `UPDATE` on the due-intent table and
`INSERT` on the outbox. Scope parameters do not isolate tenants. To restrict which occurrences a
login can reach, deploy row-level security policies; PostgreSQL applies them before the batch limit,
so hidden occurrences take no slot.

Keep cancelled and released rows for the module's lifetime. Nothing prunes them; deleting one ends
the protection against reusing its key, and deleting a pending one loses the message. Before 1.0 a
release may change the table without reading rows stored by an earlier version; the changelog's
breaking changes state what to do.

Calendars belong to the optional
[recurrence package](../Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres/README.md), which
stages into this contract. [Contribution sets](contributions.md) use it for their timeout signal.

The [shared behaviour suite](../tests/StorageBehaviour/SchedulingBehaviour.DueIntents.cs) states the
contract and runs through
[plain Npgsql](../tests/MessagingPostgres.Tests/NpgsqlSchedulingTests.cs). The release plan, row
security and isolation have their own
[PostgreSQL tests](../tests/MessagingDueIntentsPostgres.IntegrationTests/PostgresSchedulingTests.cs),
beside an [EF context's use](../tests/MessagingDueIntentsPostgres.IntegrationTests/EfContextDueIntentTests.cs).
