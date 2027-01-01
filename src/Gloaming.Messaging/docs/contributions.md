# Contribution sets

This guide is for a module that waits for several named results, such as the answers of three reviewers. A
contribution set stores what each expected contributor adds, and enqueues one message when enough have
arrived, or one other message if it times out first.

The required count says only that enough has arrived. Who may contribute, what a quorum means and which set
is current are your decisions. It needs the storage package of
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#contribution-sets) or
[SQLite](../Gloaming.Messaging.Sqlite/README.md#due-intents-and-contribution-sets).

## Setup

Create both tables in a migration you own, from `PostgresMessagingSchema.CreateContributionTablesSql` or its
SQL Server or SQLite counterpart, or from the EF mapping. They belong in the same database as the module's outbox and
[due-intent](due-intents.md) tables; the due intents hold the timeout signal.

```csharp
var sets = new PostgresContributionSets<Work>(
    new StorageTable("work", "contribution_sets"),
    new StorageTable("work", "contributions"),
    outbox,      // IOutbox<Work>, for the notices
    dueIntents); // IDueIntents<Work>, for the timeout signal

// Or, resolved as IContributionSets<Work>:
services.AddPostgresOutbox<Work>(outboxTable);
services.AddPostgresDueIntents<Work>(dueIntentTable, outboxTable);
services.AddPostgresContributionSets<Work>(setTable, contributionTable, maxExpected: 200);
```

On SQL Server the names start with `SqlServer`. On SQLite they start with `Sqlite`, and both contribution tables
have the same schema: `main` or one attached database.

## Register

```csharp
var key = new ContributionSetKey(scope, workId, generationId);
var definition = new ContributionSetDefinition(
    expected: ["alpha", "beta", "gamma"],
    required: 2,
    completion: readyNotice,
    timeout: new ContributionTimeout(dueAt, signal, timedOutNotice)); // or null

await using var transaction = await connection.BeginTransactionAsync(token);
await sets.RegisterAsync(transaction, key, definition, token);
await transaction.CommitAsync(token);
```

Every operation writes at once on your transaction, and never commits. An EF caller passes
`GetDbTransaction()` of its context's transaction.

- The definition is stored and never changes. The contributors differ and follow the [key
  rule](../Gloaming.Messaging/README.md#shared-storage-rules), and the required count is from 1 through
  their number.
- A store accepts up to its `maxExpected` contributors in one set, 100 by default, and refuses more with
  `ArgumentException`.
- The three messages need different IDs that the module's outbox doesn't hold.
- With a timeout, registration also stages the signal as a due intent under the key
  `(ScopeKey, WorkId, GenerationId)`, which is then taken. A key that is in use fails with the driver's
  unique violation.
- Registering another generation doesn't close an earlier one.

## Add

`AddAsync(transaction, key, contributorId, new ContributionValue(name, schemaVersion, payload), token)`
locks the set, waits for another operation on it (on SQLite, for any other writer), and returns:

| Result | Meaning |
| --- | --- |
| `Accepted` | The content is stored; the set needs more. |
| `Duplicate` | The contributor has already added equal content, whether or not the set has closed. |
| `Completed` | The content is stored and reached the required count. The completion notice is in the outbox, and a signal that is still pending is suppressed. |
| `AlreadyCompleted`, `AlreadyTimedOut` | The set had closed; the new content isn't stored. |

Content is equal when its name, version and JSON value are, compared as [the inbox compares
payloads](inbox.md#intake-before-acceptance). Other content from the same contributor throws
`ContributionConflictException`, also after the set closed. A contributor that the set doesn't expect throws
`ArgumentException`, and a set that doesn't exist or isn't visible `InvalidOperationException`. SQL Server first
waits for an open registration of the set.

## Time out

The signal is an ordinary due intent: your [release](due-intents.md#release) puts it in the outbox when it
is due. It closes nothing by itself. Its receiver checks that the work is still relevant and calls
`TimeoutAsync(transaction, key, observedAt, token)`, with an instant in UTC at whole microseconds:

| Result | Meaning |
| --- | --- |
| `TimedOut` | The set closed, and its timeout outcome is in the outbox. |
| `NotDue` | `observedAt` is before the due instant; nothing changed. |
| `AlreadyCompleted`, `AlreadyTimedOut` | The set had already closed. |

A set without a timeout throws `InvalidOperationException`.

A last contribution and a due timeout have one winner, whichever locks the set first. `AddAsync` does
not check the deadline. A contribution can still complete the set after the due instant if no timeout
has closed it. Check a strict deadline before you call `AddAsync`.

Closing a set doesn't need the signal's row. A signal that someone deletes while it is pending is never
released, so nothing then prompts the timeout.

## Transactions and failures

- Adding and timing out refuse some isolation levels; the
  [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation),
  [SQL Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions) packages list them.
- **Sizes.** Each contribution and each of the three messages must fit the store's `maxPayloadBytes`, and
  the signal the due intents' budget too; `JsonException` refuses a larger one before any SQL. The outbox
  checks its own budget when a notice is enqueued, so a set can be registered whose notice the outbox then
  refuses: the closing call throws `JsonException`, and the set stays open. On PostgreSQL a notice [can have
  grown](../../Gloaming.Json/README.md#a-value-can-read-back-longer), so give the outbox a larger budget
  than the set.
- When a database operation throws, roll the transaction back and try again in a new one. Adding the same
  content after a lost commit response returns `Duplicate`.
- **Release in a transaction of its own.** The same goes for suppressing a signal yourself and for a retention
  batch of the due intents. On PostgreSQL and SQL Server, a transaction that does one of these to a set's signal
  and then adds to the set or times it out deadlocks with a call that is closing the set and waits for that
  signal. A release takes what is due in its whole scope, so it can hold the signal of any set there. The
  database ends one of the two transactions, and its caller gets the driver's exception: error 40P01 on
  PostgreSQL, 1205 on SQL Server. Roll that transaction back and run all of it again in a new one.
- **A set that other SQL left unreadable** throws `InvalidDataException` before any write, and so does the
  contributor's own earlier contribution. The others are only counted, so an unreadable one doesn't stop the
  set. Move to a new generation, or repair the rows, and suppress a signal that is still pending by its key.
- Adding and timing out lock the set, which needs the right to update it. When PostgreSQL's row security
  lets a login read a set but not update it, both throw the `InvalidOperationException` of a missing set.

## Grants and retention

On PostgreSQL and SQL Server a login needs `SELECT`, `INSERT` and `UPDATE` on the set and due-intent tables;
`SELECT` and `INSERT` on the contribution table; and `INSERT` on the outbox. On PostgreSQL it also needs `USAGE`
on their schemas. A scope isolates no tenant.

There is no retention for sets. Keep the rows for the module's lifetime: without them, a repeat is no longer
recognized. A set's `closed_at` records the database's time in the call that completed it or timed it out,
and is empty while the set is open.
