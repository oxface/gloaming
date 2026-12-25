# Committed event feed on SQLite

This optional package implements the
[committed feed contract](../Gloaming.EventSourcing/README.md#committed-event-feed-contract) over
the caller's Microsoft.Data.Sqlite connection and transaction, for single-node applications and
tests. It references only the core package and Microsoft.Data.Sqlite; EF reducers run through the
[EF projection runner](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#committed-feed-projection-runner).
Its contract is weaker than [PostgreSQL's](../Gloaming.EventSourcing.Postgres/README.md) in the
ways listed in [the SQLite contract](#the-sqlite-contract); a reducer that reads only the
canonical envelope runs unchanged on both.

## Installation

The consumer owns the database file, migrations and source journal constraints. Select a permanent
`EventFeedLocation(database, feedId)`, where the database is `main` or an attached database's
name; the feed's tables and every source table must be in that database, because a SQLite trigger
writes only tables of its own database. Pass fixed `EventFeedSource` bindings to
`SqliteEventFeedSchema.Create`, review the returned SQL and execute the complete script in one
migration transaction. SQLite's single writer keeps source writers out until it commits. Existing
binaries need no feed registration: the trigger captures their subsequent inserts too. Startup
never installs SQL.

A source is an ordinary table. Because SQLite types values per row, the script checks each
declared column's affinity (`WholeNumber` an `INT` type, every other type a `TEXT`, `CHAR` or `CLOB`
type), that keys and the version are `NOT NULL`, that the event key is the complete primary key in
declared order, and that every retained row holds a value of its declared type: integers stored as
integers, UUIDs as hyphenated text in either case, instants as ISO 8601 date-and-time text with or
without an offset, naming a calendar date that exists and an hour below 24, and JSON as valid JSON
text. Text without an offset is read as UTC, so store a
`DateTime` in UTC; Microsoft.Data.Sqlite and EF store a `DateTimeOffset` with its offset.
Baseline history must begin at 1 without per-stream gaps or duplicates. A failed check aborts the
script with its message, such as `Feed source rows require valid declared column values`.
Each stream-key and event-key JSON array, as stored text, takes at most 512 UTF-8 bytes
(`Feed stream and event keys require at most 512 bytes`), and no two rows of a source may render
the same event key (`Feed event keys must be unique per source`): a UUID stored in two letter
cases is one event key, though a text primary key compares the two spellings as distinct.
The capture trigger applies the same value and key checks to each new row and aborts the writer's
statement under the `ABORT`, `FAIL`, `IGNORE` and `ROLLBACK` conflict policies alike: an
`INSERT OR IGNORE` or `INSERT OR FAIL` keeps neither the refused row nor a feed position.
Source UPDATE and DELETE are [refused](../tests/Behaviour/Feed/FeedReadBehaviour.cs) by installed
triggers. Do not write sources with `INSERT OR REPLACE` or `REPLACE`: SQLite fires no delete trigger
for the row a replace removes unless `PRAGMA recursive_triggers` is on.

The feed also holds a second copy of every declared column. Settle how you
[erase personal data](../Gloaming.EventSourcing/README.md#personal-data-in-events) before you install
it.

Existing history becomes a synthetic baseline: each retained row gets its own position, from 1, in
source, stream-key, version and event-key order. An empty baseline leaves position 1 empty.

## The SQLite contract

- **One position per captured row.** There is no transaction grouping: a page boundary can fall
  anywhere, including inside one source transaction, and a cursor is the row's position.
- **A stream's rows arrive in version order.** Capture refuses any version but the stream's next,
  with `Feed capture requires each stream's next version`, so a stream's feed order is its version
  order. One transaction that inserts a stream's versions out of order fails. The
  [EF event store](../Gloaming.EventSourcing.EntityFrameworkCore/README.md) assigns its event ids
  in version order, because EF inserts one save's rows in key order.
- **A turn or activation holds the single database writer.** Microsoft.Data.Sqlite's default
  transaction, which the example below and the EF runner use, takes the write lock when it begins;
  a deferred transaction takes it at the turn's first statement. Either way the lock is held until
  the caller's transaction ends, so every writer, business writes included, waits for as long as the
  reducer runs. Keep reducers short. A writer or a competing turn waits up to its command timeout,
  which defaults to its connection's default timeout (below), and then fails with the driver's
  `SQLITE_BUSY` error; a SQLite turn or activation never returns `Busy`.
- **Transactions are serializable.** Microsoft.Data.Sqlite runs a transaction serializably whatever
  isolation level is requested, except read-uncommitted on a shared-cache connection. A read inside
  a transaction that wrote source rows returns its own uncommitted captures; read outside such a
  transaction.
- **A `COMMIT` sent as SQL text is not noticed.** A reducer that ends the turn's transaction through
  Microsoft.Data.Sqlite, or with `ROLLBACK` as SQL text, fails the turn before the checkpoint
  advances. The driver does not learn of a `COMMIT` sent as SQL text: the turn then returns
  `Applied`, and the checkpoint is stored apart from the output the reducer committed. A reducer
  must not send one. The turn also doesn't notice a rollback to a savepoint that the caller set
  before it: the checkpoint can then advance without the reducer's output.
- **Single node.** Use a local file, not a network file system, and one process or cooperating
  processes on one host. Row-level security, roles and grants do not exist: any connection that can
  write the file can write or drop the feed's tables and triggers.

Feed commands set no timeout of their own; each inherits its connection's default timeout. That is
the connection string's `Default Timeout` (30 seconds unless set), until
`SqliteConnection.DefaultTimeout` is set. You can set it, and so does EF's SQLite provider: with
its `CommandTimeout` option set, it writes that value to a connection that EF creates or that you
pass to `UseSqlite`, so feed commands take it too. A connection set with `SetDbConnection` keeps
its own default, and `SetCommandTimeout` on an open context leaves the default unchanged.

Envelope bytes are the UTF-8 length of the stored JSON text in a UTF-8 database, Microsoft.Data.Sqlite's
default; a UTF-16 database is not supported. The
[contract's limits](../Gloaming.EventSourcing/README.md#committed-event-feed-contract) apply
unchanged.

## Reads and turns

```csharp
var feed = new SqliteEventFeed(new EventFeedLocation("main", feedId));
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync(token);
var page = await feed.ReadAsync(connection, null, FeedCursor.Start(feedId), limits, token);

await using var transaction = await connection.BeginTransactionAsync(token);
var turn = await feed.ProjectNextAsync(transaction, generation, projection, limits, token);
if (turn.Status == ProjectionTurnStatus.Applied)
    await transaction.CommitAsync(token);
else
    await transaction.RollbackAsync(token);
```

Turns and activation require an open Microsoft.Data.Sqlite transaction; another driver throws
`InvalidOperationException`. A `feed_id` in `feed_head` that other SQL left unreadable throws
`InvalidDataException`, which names the table and the column.

## Inspect state after an indeterminate commit

After the EF runner throws `CommitNotConfirmedException`, or the caller's own commit of a turn or
activation is not acknowledged, open a fresh connection and read the active pointer and the
candidate's checkpoint in one statement, binding the exact projection name and candidate generation
as parameters:

```sql
SELECT a.generation AS active_generation, c.definition AS definition_id, c.cursor
FROM (SELECT @name AS name, @generation AS generation) AS requested
LEFT JOIN "main".projection_active AS a ON a.name = requested.name
LEFT JOIN "main".projection_checkpoints AS c
    ON c.name = requested.name AND c.generation = requested.generation;
```

The result has the same meaning as on
[PostgreSQL](../Gloaming.EventSourcing.Postgres/README.md#inspect-state-after-an-indeterminate-commit):
current committed state, not the outcome of a particular attempt.

The [shared feed suite](../tests/Behaviour/Feed/EventSourcing.FeedBehaviour.csproj) proves the
shared contract on SQLite; the [SQLite feed tests](../tests/EventSourcingSqlite.Tests/SqliteFeedTests.cs)
prove one position per row, version-order capture with an event store append, installation
refusals and a turn that excludes writers and a competing turn.

## Not supported

- Transaction grouping, concurrent turns or turns that leave writers running.
- Row-level security, roles or grants, and network file systems.
- Online source-set expansion, prefix trimming, automatic expiry, feed removal and automated
  retention of old generations.
- A skip or dead-letter cursor and automatic retry of a failed turn.
- Capture of undeclared columns, or of a whole row.
