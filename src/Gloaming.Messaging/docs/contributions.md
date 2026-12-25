# Contribution sets

A contribution set collects named content from expected contributors and enqueues one message when
enough have arrived, or one other message if it times out first. The contract is
`IContributionSets<TStore>` in [`Gloaming.Messaging`](../Gloaming.Messaging/README.md);
[`Gloaming.Messaging.Postgres`](../Gloaming.Messaging.Postgres/README.md) implements it on
PostgreSQL as `PostgresContributionSets<TStore>`, and
[`Gloaming.Messaging.Sqlite`](../Gloaming.Messaging.Sqlite/README.md#due-intents-and-contribution-sets)
on SQLite as `SqliteContributionSets<TStore>`. SQL Server has no implementation.

The required count is technical readiness only. Who may contribute, what a quorum means, approval
and which generation is current stay with the consumer. There is no worker or clock.

Every operation writes at once on the transaction the caller passes, and never commits.

## Setup

Create both tables from `PostgresMessagingSchema.CreateContributionTablesSql`, copied into a
migration you own, or from the [EF mapping](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md),
in the same database as the module's outbox and [due-intent](due-intents.md) tables. The due-intent
table is needed for the timeout signal.

```csharp
var sets = new PostgresContributionSets<Work>(
    new StorageTable("work", "contribution_sets"),
    new StorageTable("work", "contributions"),
    outbox,      // IOutbox<Work>, for the notices
    dueIntents); // IDueIntents<Work>, for the timeout signal

// Or, resolved as IContributionSets<Work>:
services.AddPostgresOutbox<Work>(outboxTable);
services.AddPostgresDueIntents<Work>(dueIntentTable, outboxTable);
services.AddPostgresContributionSets<Work>(setTable, contributionTable, maximumExpected: 200);
```

On SQLite the same names start with `Sqlite`, and both contribution tables have the same schema:
`main` or one attached database.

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

An EF caller passes `transaction.GetDbTransaction()` of its context's transaction.

The definition is stored and never changes: ordinally distinct contributors, a required count from 1
through their number, and complete envelopes for the notices. A store accepts up to its
`maximumExpected` contributors in one set, 100 by default, and refuses a larger definition with
`ArgumentException`. The messages need different delivery identities, unused in the module's outbox.
Scope and contributor keys follow the
[key rule](../Gloaming.Messaging/README.md#shared-storage-rules).

With a timeout, registration also stages the signal as a due intent under the key
`(ScopeKey, WorkId, GenerationId)`. That key is reserved for the set. A reused key fails with the
driver's unique-violation exception. Registering another generation doesn't close an earlier one.

## Add

`AddAsync(transaction, key, contributorId, new ContributionValue(name, schemaVersion, payload), token)`
locks the set, waiting for another operation on it (on SQLite, for any other writer), and returns:

| Result | Meaning |
| --- | --- |
| `Accepted` | The content is stored; the set needs more. |
| `Duplicate` | The contributor already added equal content, whether or not the set has closed. |
| `Completed` | The content is stored and reached the required count; the completion notice is in the outbox and a pending timeout signal is cancelled. |
| `AlreadyCompleted`, `AlreadyTimedOut` | The set had closed; the new content is not stored. |

Content is equal when its name, version and JSON value are: object property order and number
spelling don't matter, array order does. Different content from the same contributor throws
`ContributionConflictException`, with the set's `Key` and the `ContributorId`, also after the set
closed. A contributor the set doesn't expect throws `ArgumentException`.

## Time out

The signal is an ordinary due intent: the module's [release](due-intents.md#release) puts it in the
outbox when it is due. The signal alone closes nothing. Its receiver checks that the work is still
relevant and calls `TimeoutAsync(transaction, key, observedAt, token)`:

| Result | Meaning |
| --- | --- |
| `TimedOut` | The set closed and its timeout outcome is in the outbox. |
| `NotDue` | `observedAt` is before the due instant; nothing changed. |
| `AlreadyCompleted`, `AlreadyTimedOut` | The set had already closed. |

A last contribution and a due timeout have one winner, whichever locks the set first. `AddAsync`
reads no clock, so a contribution can still complete the set after the due instant if no timeout
closed it. Enforce a strict business deadline before calling it.

Closing a set doesn't need the signal's row in the due-intent table. A signal deleted while still
pending is never released, so nothing then prompts the timeout.

## Transactions and failures

- On PostgreSQL `RegisterAsync` accepts any isolation level. `AddAsync` and `TimeoutAsync` require
  ReadCommitted and throw `InvalidOperationException` otherwise, before any SQL. SQLite transactions
  are serializable, so nothing is required there. Every operation refuses an ambient
  `System.Transactions` transaction.
- Contributions and all three messages are bounded by the store's `maximumPayloadBytes` (1 MiB by
  default) where they enter the database. The outbox applies its own budget when a notice is
  enqueued, before the closing operation writes anything, and fails the call with `JsonException`.
  PostgreSQL renders numbers written with an exponent in positional form, up to 320 characters
  longer each, so give the outbox a budget that allows for them
  ([size budget](../../Gloaming.Json/README.md#size-budget)).
- When a call throws, roll the transaction back. After a failed database statement, retry on a new
  one. An equal `AddAsync` after a lost commit response returns `Duplicate`.
- `AddAsync` reads the set and the contributor's own earlier contribution, and only counts the
  others. When the set or that contribution no longer decodes, which only another writer could
  cause, it throws `InvalidDataException` before any write. Another contributor's unreadable
  content doesn't stop it. `TimeoutAsync` reads the set and no contributions.
- Adding and timing out lock the set, which needs the right to update it. When row security lets a
  role read a set but not update it, PostgreSQL hides the set from the lock, and both throw the
  `InvalidOperationException` for a missing set before any write.
- A refused set stalls only itself. If its signal is still pending, it can be suppressed by its
  due-intent key. Move the consumer's current-generation row to a new generation, or repair the
  rows with SQL.

## Operations

On PostgreSQL a module login needs schema `USAGE`; `SELECT`, `INSERT` and `UPDATE` on the set and
due-intent tables; `SELECT` and `INSERT` on the contribution table; and `INSERT` on the outbox.
These grants are not tenant isolation.

Keep the set and contribution rows for the module's lifetime: deleting them ends the duplicate and
conflict protection.
Before 1.0 a release may change the tables without reading rows stored by an earlier version.

The [shared behaviour suite](../tests/Behaviour/Storage/SchedulingBehaviour.Contributions.cs) states
the contract, with its [races](../tests/Behaviour/Storage/SchedulingBehaviour.Competition.cs), and
runs through [plain Npgsql](../tests/MessagingPostgres.Tests/NpgsqlSchedulingTests.cs) and
[plain Microsoft.Data.Sqlite](../tests/MessagingSqlite.Tests/SqliteSchedulingTests.cs).
