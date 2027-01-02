# Gloaming.EventSourcing.Postgres

The committed event feed on PostgreSQL 18, on the caller's Npgsql connection and transaction.

## When to use it

A projection needs the events of all streams of a module on PostgreSQL, in one feed order that leaves no committed
event out. Two costs come with it: [a slow transaction delays every writer of the feed](#installation-and-write-cost),
and [no event can be removed](#runtime-grants-and-retention).

## Install

```bash
dotnet add package Gloaming.EventSourcing.Postgres
```

It brings `Gloaming.EventSourcing` and Npgsql, and not EF Core.

## Example

```csharp
var location = new EventFeedLocation("feed", feedId);
var ledger = new EventFeedSource(
    "ledger", "ledger", "events",
    [
        new("event_id", EventFeedColumnType.Uuid),
        new("stream_id", EventFeedColumnType.Uuid),
        new("stream_version", EventFeedColumnType.WholeNumber),
        new("event_name", EventFeedColumnType.Text),
        new("payload", EventFeedColumnType.Json),
    ],
    streamKeyColumns: ["stream_id"], versionColumn: "stream_version", eventKeyColumns: ["event_id"]);
string script = PostgresEventFeedSchema.CreateFeedSql(location, [ledger]); // review it, and run it in a migration

var feed = new PostgresEventFeed(location);
var limits = new FeedLimits(maxEvents: 128, maxPayloadBytes: 2 * 1024 * 1024);
var generation = new ProjectionGeneration("balances", "2026-v2", "balances-reader-v2");

await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
var turn = await feed.ProjectNextAsync(transaction, generation, new BalancesProjection(), limits, cancellationToken);
if (turn.Status == ProjectionTurnStatus.Applied)
    await transaction.CommitAsync(cancellationToken);
else
    await transaction.RollbackAsync(cancellationToken);
```

## Guides

- [Committed event feed contract](../Gloaming.EventSourcing/README.md#committed-event-feed-contract): sources, the
  envelope, cursors, turns and activation on every database. This page adds what is specific to PostgreSQL.
- [Run a projection with EF Core](../docs/maintenance.md#run-a-projection): the runner owns the transaction, save and
  commit.
- [Installation](#installation-and-write-cost), [grants, retention and restores](#runtime-grants-and-retention),
  [reads and turns](#reads-and-turns) and [an indeterminate commit](#inspect-state-after-an-indeterminate-commit).

## Installation and write cost

You own the schemas, migrations, roles and the constraints of the source tables. Create a schema for the feed that
only trusted roles can change, and choose a `feedId` that never changes. Run the complete script in one migration
transaction; nothing installs it at startup.

- **Pause the writers of the source tables for the rollout.** The script locks every source table before it reads
  history, so it waits for a writer that is already in a transaction. Once it is committed, the trigger also captures
  what older versions of your application insert.
- **A source is an ordinary append-only table:** no inheritance, partitioning, row-level security or rewrite rules. A
  `Text` column is `text` or `varchar`, `WholeNumber` is `smallint`, `integer` or `bigint`, `Uuid` is `uuid`,
  `Timestamp` is `timestamptz`, `Json` is `json` or `jsonb`. Key columns and the version are `NOT NULL`. The script
  refuses a source that fails a check; nothing checks it again later.
- **Stored history starts at version 1 in each stream,** without gaps or duplicates.
- **A transaction can't leave a gap in a stream or fill one later.** Its **commit** then fails with `Feed capture
  requires each stream's next version` and SQLSTATE `P0001`, and
  [nothing of it stays](../tests/EventSourcingPostgres.Tests/FeedVersionTests.cs). The inserts themselves succeed, so
  expect the `PostgresException` from `CommitAsync`. A single statement without a transaction of its own commits by
  itself, so there the statement fails. Within one transaction the order of the inserts doesn't matter, because its
  events share a position and are read by version.
  - After `SET CONSTRAINTS ALL IMMEDIATE` the check no longer waits: that statement checks what the transaction has
    captured so far, and each later event is checked at its insert, so it must be its stream's next. A save whose
    inserts EF reorders then fails.
  - A repeated version fails at the insert as a unique violation, and one below 1 as a check violation.
- **The stream key and the event key,** each as a `jsonb` array, are at most 512 bytes by `pg_column_size`.
- **The installed triggers refuse `UPDATE`, `DELETE` and `TRUNCATE`** on the source tables.

**Events from before the installation have no original order across streams.** Each gets its own position, from 1,
ordered by source, stream key, version and event key; the order in which they were committed can't be recovered. The
same order applies within one position later. Keys are compared as their JSON text in `C` collation, so a number in a
key is ordered as text.

**A slow or prepared transaction delays every writer of the feed.** The first captured insert of a transaction locks
the feed's one head row until the transaction ends, and the transaction's later inserts share its position. That makes
the order complete: nothing is published late behind a cursor. A rollback, also to a savepoint, removes the position
and the copies together. Measure this under your load.

A transaction that saves several streams one by one can deadlock with a writer of just one of them, so
[append them all and save once](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#several-streams-in-one-transaction).
Deadlocks, serialization failures, cancellation and statement timeouts reach the writer as usual: roll back and decide
again.

A page starts at its cursor's position through the primary key, so a long backfill doesn't slow down. Continuing
inside a transaction that captured many rows scans the rows of that transaction.

## Runtime grants and retention

Install with a migration owner that is not a superuser. The functions that capture events and check their
versions are `SECURITY DEFINER` with a fixed search path, and `PUBLIC` can't execute them.

| Role | Needs |
| --- | --- |
| Writers of the source tables | `INSERT` on those tables; nothing on the feed's tables or functions. |
| Projections | `SELECT` on `feed_head` and the feed's entries; `SELECT`, `INSERT` and `UPDATE` on the checkpoints and on the active pointer; what their reducers write. For activation also `UPDATE (singleton)` on `feed_head`, which `FOR UPDATE` requires; that column allows only `true`. |
| Readers | `SELECT` on the output tables and the active pointer. |

Give no runtime role `CREATE` on the schema, the right to replace or disable a trigger or function, or the right to
change source rows or delete from the feed. A projection's role can change its progress, so trust it for that.

**Keep the source rows, the feed's rows, its identity and its sources for the lifetime of the feed.** A change of
sources or key encoding, or a major upgrade of PostgreSQL, needs a reviewed migration or a new feed that is filled
again. Before 1.0, [a release may change the stored format](../../../docs/compatibility.md#pre-10-versions) without
reading what an earlier one wrote.

**The feed is final for personal data.** Its triggers refuse to [change](../tests/Behaviour/Feed/FeedReadBehaviour.cs)
or [truncate](../tests/EventSourcingPostgres.Tests/FeedTests.cs) the source rows, and it keeps a second copy of every
declared column. Settle [erasure](../Gloaming.EventSourcing/README.md#personal-data-in-events) before you install it.

**After a logical restore into another cluster,** such as `pg_dump` and `pg_restore`, commit this statement as the
migration owner before the writers resume, with your schema in place of `feed`:

```sql
UPDATE "feed".feed_head SET last_transaction = pg_catalog.pg_current_xact_id() WHERE singleton;
```

Capture groups rows by the transaction ID that it stores in `last_transaction`. The restore copies that ID from the
old cluster, and a new transaction can receive the same one. Its rows would then join the last position, and every
projection that has already reached that position would **skip them for good**. A physical copy, such as a base backup
or a replica, continues the IDs and needs no step.

## Reads and turns

- **A turn or activation needs an open Npgsql transaction at `ReadCommitted`.** Another isolation level or driver
  throws `InvalidOperationException`.
- **A read** runs outside a transaction, or in one that hasn't captured rows itself; otherwise it throws
  `InvalidOperationException`.
- **`Busy`** comes from an advisory lock for each feed, projection and generation, at once and without a queue. A hash
  collision can return it for no other reason.
- **A turn doesn't block the source writers.** An activation waits for every transaction that has captured rows and
  then holds new ones until your transaction ends.
- **Cancelling a call ends its wait for a lock.** It throws `OperationCanceledException` with your token. When the
  statement ended with another error of PostgreSQL after you cancelled, that is the inner exception; the call can't
  tell whether your cancellation caused it. A turn can be cancelled after it wrote the generation's first checkpoint,
  so roll its transaction back.
- **The timeout** is the connection string's `Command Timeout`. An EF context's command timeout doesn't apply to the
  feed's SQL, so set both.

Just before the reducer runs, the turn sets the savepoint `gloaming_feed_reducer`, and it releases it with the
statement that advances the checkpoint. When the reducer ended the transaction, also when it began another, released
this savepoint or an earlier one, or rolled back to an earlier one, the turn throws `InvalidOperationException` and
the checkpoint doesn't advance. When you cancelled before that statement ended, and PostgreSQL refused it for this
reason, the `InvalidOperationException` is inside the `OperationCanceledException` that you get. After a reducer that
ended the transaction and began no other, the statement doesn't run, and you get the `InvalidOperationException`
itself. What the reducer committed stays stored. A reducer that rolls back to `gloaming_feed_reducer` itself discards
its own output, and **the turn doesn't notice that: the checkpoint advances.**
After a turn that throws, roll back: the savepoint can still be open.

### Choose the byte limit

A page's limit counts the envelope as PostgreSQL renders it, in UTF-8. The payload in it can be larger than the text
that the event store's [budget](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission) measured,
because `jsonb` [reads back longer](../../Gloaming.Json/README.md#a-value-can-read-back-longer), and the envelope adds
the other declared columns. For the columns of `StoredEventRecord` and payloads without exponent notation, one and a
half times the budget plus 2 KiB is enough; with exponent notation a payload can be about 55 times as long.

`EventStore.AppendAsync` keeps the payloads that it writes within 64 nested containers and the budget. Other writers,
also event rows that you stage through EF yourself, must keep to the same bounds, for example with
[`JsonAdmission`](../../Gloaming.Json/README.md), and bound their other columns. **One row over the limit stops every
projection at that event.**

## Inspect state after an indeterminate commit

When the EF runner throws `CommitNotConfirmedException`, or your own commit of a turn or activation isn't
acknowledged, the write can be stored or not. Read what is stored: open a new connection to the primary, not a
replica, and run this statement on its own. Bind `$1` to the projection name and `$2` to the generation, as text
parameters; replace only the schema `"feed"`, with the one from your trusted configuration, quoted as an identifier.

```sql
SELECT a.generation AS active_generation, c.definition_id, c.cursor
FROM (VALUES ($1::text, $2::text)) AS requested(name, generation)
LEFT JOIN "feed".projection_active AS a ON a.name = requested.name
LEFT JOIN "feed".projection_checkpoints AS c
    ON c.name = requested.name AND c.generation = requested.generation;
```

It always returns one row. `active_generation` is `NULL` when the projection has no active generation; `definition_id`
and `cursor` are both `NULL` when the generation has no checkpoint. It is a plain `SELECT`: it takes no row or
advisory lock and runs no reducer.

**The result is the committed state now, not the outcome of one call.**

- The active generation is the one that readers use now. Another one can have replaced yours after a successful
  activation.
- An unchanged checkpoint soon after the commit doesn't prove a rollback: the commit can still be in flight.
- A checkpoint that moved can be the work of another turn, unless you know that none ran. The exception doesn't say
  which page was attempted.
- The cursor is opaque. Don't compare cursors as text, and don't calculate from one how many events are missing.
- It says nothing about effects outside the database.

Then decide. A new turn runs the reducer from the stored checkpoint; check first that `definition_id` is the one that
your reducer has. A new activation holds the writers and can change the pointer, so choose the expected generation
deliberately; even `AlreadyActive` isn't a read-only check.

An observer role needs only this:

```sql
GRANT USAGE ON SCHEMA "feed" TO projection_observer;
GRANT SELECT (name, generation) ON "feed".projection_active TO projection_observer;
GRANT SELECT (name, generation, definition_id, cursor) ON "feed".projection_checkpoints TO projection_observer;
```

It can then read these columns for every projection in the schema.

## Not supported

- Adding a source to an installed feed, removing old events or the feed, and cleaning up old generations.
- Skipping an event, and retrying a failed turn by itself.
- Row-level security on the feed or its sources. Installation refuses it on a source.
- Capturing an undeclared column, or a whole row.
- Setting up a new service from the feed: it fills projections from its fixed sources, and nothing else.
