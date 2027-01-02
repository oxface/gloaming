# Gloaming.EventSourcing.Sqlite

The committed event feed on SQLite, on the caller's Microsoft.Data.Sqlite connection and transaction.

## When to use it

A projection needs the events of all streams of a module, in one order and without gaps, in a single-node application
or in tests. **While a turn runs, nothing else can write to the database;** see
[the SQLite contract](#the-sqlite-contract) for this and the other differences from
[PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md). A reducer that reads only the envelope runs unchanged on
both.

## Install

```bash
dotnet add package Gloaming.EventSourcing.Sqlite
```

It brings `Gloaming.EventSourcing` and Microsoft.Data.Sqlite, and not EF Core.

## Example

```csharp
var location = new EventFeedLocation("main", feedId);
string script = SqliteEventFeedSchema.CreateFeedSql(location, [ledger]); // review it, and run it in a migration

var feed = new SqliteEventFeed(location);
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
var turn = await feed.ProjectNextAsync(transaction, generation, projection, limits, cancellationToken);
if (turn.Status == ProjectionTurnStatus.Applied)
    await transaction.CommitAsync(cancellationToken);
else
    await transaction.RollbackAsync(cancellationToken);
```

`ledger` is an [`EventFeedSource`](../Gloaming.EventSourcing/README.md#sources-and-the-envelope) whose schema is
`main` too.

## Guides

- [Committed event feed contract](../Gloaming.EventSourcing/README.md#committed-event-feed-contract): sources, the
  envelope, cursors, turns and activation on every database. This page adds what is specific to SQLite.
- [Run a projection with EF Core](../docs/maintenance.md#run-a-projection): the runner owns the transaction, save and
  commit.

## Installation

You own the database file, the migrations and the constraints of the source tables. `EventFeedLocation` takes `main`
or the name of an attached database, and a `feedId` that never changes. The feed's tables and every source table are
in that one database, because a SQLite trigger writes only to its own. Run the complete script in one migration
transaction, which also keeps writers out until it commits; nothing installs it at startup. Afterwards the trigger
also captures what older versions of your application insert.

SQLite stores a type for each value, so the script checks the columns and every stored row, and the trigger checks
each new row in the same way:

| Column type | Declared in SQLite as | Value |
| --- | --- | --- |
| `WholeNumber` | a type with `INT` | an integer |
| `Uuid` | a type with `TEXT`, `CHAR` or `CLOB` | hyphenated text, upper or lower case |
| `Timestamp` | the same | ISO 8601 date and time of a date that exists, with an hour below 24, with or without an offset |
| `Json` | the same | valid JSON text |
| `Text` | the same | text |

- **A `Timestamp` without an offset is read as UTC.** Microsoft.Data.Sqlite and EF store a `DateTimeOffset` with its
  offset, but a `DateTime` without one, so store it in UTC.
- **Keys and the version are `NOT NULL`,** and the event key is the whole primary key in declared order. Each key as a
  JSON array takes at most 512 UTF-8 bytes.
- **No two rows of a source have the same event key.** One UUID in two letter cases is the same event key, although a
  text primary key accepts both.
- **Stored history starts at version 1 in each stream,** without gaps or duplicates.

A failed check aborts the script, or the statement of the writer, with its message, such as `Feed source rows require
valid declared column values`. That holds under `INSERT OR IGNORE` and `INSERT OR FAIL` too: the refused row isn't
kept.

- **The installed triggers refuse `UPDATE` and `DELETE`** on the source tables
  ([test](../tests/Behaviour/Feed/FeedReadBehaviour.cs)). Don't write to them with `INSERT OR REPLACE` or `REPLACE`:
  SQLite fires no delete trigger for the row that these remove, unless `PRAGMA recursive_triggers` is on.
- **The feed is final for personal data:** it keeps a second copy of every declared column. Settle
  [erasure](../Gloaming.EventSourcing/README.md#personal-data-in-events) before you install it.
- **Events from before the installation have no original order across streams.** Each gets its own position, from 1,
  ordered by source, stream key, version and event key.

## The SQLite contract

- **One position for each row.** A page can end anywhere, also inside one source transaction.
- **A stream's rows arrive in version order.** Capture refuses any version but the stream's next, with `Feed capture
  requires each stream's next version`, so a transaction that inserts a stream's versions out of order fails. The
  [EF event store](../Gloaming.EventSourcing.EntityFrameworkCore/README.md) inserts them in order, unless an event row
  has a foreign key of your own to a row that the same save adds: EF then writes that event after the others, and
  capture refuses the save. Save such a row first, in the same transaction, and then append.
- **A turn or activation holds the single database writer** until your transaction ends, so every other writer waits
  while the reducer runs. Keep reducers short. The transaction in the example and the EF runner's take the write lock
  when they begin; a deferred transaction takes it at the turn's first statement. Another writer or turn waits up to
  [its command timeout](#timeouts) and then fails with the driver's `SQLITE_BUSY` error. A turn or activation never
  returns `Busy` here.
- **Cancelling a call doesn't end its wait for a lock.** It throws `OperationCanceledException` only when the lock is
  released or the timeout passes, in the second case with the driver's error inside. A turn can be cancelled after it
  wrote the generation's first checkpoint, so roll its transaction back.
- **Transactions are serializable,** whatever isolation level you ask for, except read uncommitted on a shared-cache
  connection. A read inside a transaction that wrote source rows returns its own uncommitted events, so read outside
  of it.
- **A `COMMIT` sent as SQL text is not noticed.** When a reducer ends the transaction through Microsoft.Data.Sqlite,
  or with `ROLLBACK` as SQL text, the turn fails before the checkpoint advances. The driver
  [doesn't learn of a `COMMIT`](../../Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#a-commit-sent-as-sql-text):
  the turn returns `Applied`, and the checkpoint is stored apart from the output. Both are stored, but your own commit
  then fails with `SqliteException` ("cannot commit - no transaction is active"), and so does the disposal of the
  transaction ("cannot rollback - …"). The turn also doesn't notice a rollback to a savepoint that you set before it:
  **the checkpoint can then advance without the reducer's output.**
- **Single node.** Use a local file, not a network file system, and processes on one host. There are no roles or
  grants: any connection that can write the file can change or drop the feed.
- **UTF-8 only.** Microsoft.Data.Sqlite creates UTF-8 databases; a UTF-16 database is not supported.

A turn or activation needs an open Microsoft.Data.Sqlite transaction; another driver throws
`InvalidOperationException`. When other SQL left the `feed_id` in `feed_head` unreadable, a call throws
`InvalidDataException`, which names the table and column.

### Timeouts

The feed's commands take the default timeout of their connection: `Default Timeout` in the connection string, 30
seconds unless set, or `SqliteConnection.DefaultTimeout` once that is set. EF sets it too: with the `CommandTimeout`
option, for a connection that EF creates or that you pass to `UseSqlite`. A connection that you set with
`SetDbConnection` keeps its own, and `SetCommandTimeout` on an open context doesn't change it.
[How long a call waits for the write lock](../../Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#how-long-a-call-waits-for-the-write-lock)
has the details.

## Inspect state after an indeterminate commit

When the EF runner throws `CommitNotConfirmedException`, or your own commit of a turn or activation isn't
acknowledged, open a new connection and read what is stored:

```sql
SELECT a.generation AS active_generation, c.definition_id, c.cursor
FROM (SELECT @name AS name, @generation AS generation) AS requested
LEFT JOIN "main".projection_active AS a ON a.name = requested.name
LEFT JOIN "main".projection_checkpoints AS c
    ON c.name = requested.name AND c.generation = requested.generation;
```

Bind the projection name and the generation. The result is the committed state now, not the outcome of one call;
[the PostgreSQL page](../Gloaming.EventSourcing.Postgres/README.md#inspect-state-after-an-indeterminate-commit) says
how to read it.

## Not supported

- One position for a whole transaction, and turns that run at the same time or let writers go on.
- Adding a source to an installed feed, removing old events or the feed, and cleaning up old generations.
- Skipping an event, and retrying a failed turn by itself.
- Capturing an undeclared column, or a whole row.
