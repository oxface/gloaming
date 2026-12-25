# Committed event feed on PostgreSQL

This optional PostgreSQL 18 package implements the
[committed feed contract](../Gloaming.EventSourcing/README.md#committed-event-feed-contract) over
the caller's Npgsql connection and transaction. It references only the core package and Npgsql;
EF reducers run through the
[EF projection runner](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#committed-feed-projection-runner).
Capture serializes the writers selected into the feed; see
[installation and write cost](#installation-and-write-cost).

## Installation and write cost

The consumer owns schemas, migrations, roles and source journal constraints. Create a trusted feed
schema and select a permanent `EventFeedLocation(schema, feedId)`. Pass fixed `EventFeedSource`
bindings to `PostgresEventFeedSchema.Create`, review the returned SQL and execute the complete
script in one native migration transaction. Pause source writers for rollout; installation locks
every source table in schema/table ordinal order before reading history or installing triggers. An
earlier in-flight writer finishes before the migration proceeds. Existing binaries need no feed
registration: the database trigger captures their subsequent inserts too. Startup never installs
SQL.

Supported sources are ordinary append-only tables without inheritance, partitioning, RLS or rewrite
rules. The script also checks each declared column's native type: `Text` is `text` or `varchar`,
`WholeNumber` is `smallint`, `integer` or `bigint`, `Uuid` is `uuid`, `Timestamp` is `timestamptz` and
`Json` is `json` or `jsonb`; keys and the version must be `NOT NULL`. It refuses a source that fails
any check when it runs, and nothing checks again at runtime. Baseline history must begin at 1
without per-stream gaps or duplicates. Producers retain responsibility for valid live stream order
and constraints: the feed copies facts; it is not a stream concurrency or domain validation
engine.

Each complete stream-key/event-key JSONB array must satisfy native `pg_column_size <= 512`.
Returned cursors allow up to 16,384 encoded characters, including worst-case key escaping.

Existing history becomes a **synthetic baseline**: each retained row gets its own position, from 1,
in the order described below for the rows of one position. Original historical cross-stream commit
order cannot be recovered. A read seeks to its cursor's position in the primary key, so each page of
a backfill reads about its own rows, however much the backfill has already consumed. Rows that share
the cursor's position are filtered rather than sought: resuming inside a transaction that captured
many rows scans those rows. Thereafter, the first captured insert updates an ordinary transactional
head row and retains that native write lock until transaction end. All further inserts in the
transaction reuse its position. A competing writer waits; rollback/savepoint rollback removes the
associated counter and copies together. Transaction identity groups work and never orders it. **A
slow or prepared transaction stalls every writer selected into this feed.** Measure that cost under
actual load. Native deadlocks, serialization errors, cancellation and statement timeouts remain
producer failures requiring fresh consumer decisions. A transaction that saves several streams one by
one can deadlock with a writer of just one of them, so
[append them all and save once](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#several-streams-in-one-transaction).
No sequence/timestamp completeness watermark is used.

Stream/event keys are copied as JSONB arrays; their rendered JSON text uses `C` collation for
ordering and uniqueness, independently of database locale. Within a position, order is source,
complete stream-key text, numeric stream version, complete event-key text. This is a technical
publication order; numeric key components are ordered as encoded text. Source
UPDATE/DELETE/TRUNCATE are refused by installed triggers.

## Runtime grants and retention

Install using a dedicated nonsuperuser migration owner. Capture functions are `SECURITY DEFINER`
with fixed `pg_catalog, pg_temp` search path, fully qualified owned objects, no dynamic SQL and no
PUBLIC execute. Runtime source writers need ordinary source INSERT grants, no feed-table writes
or function ownership. Do not grant runtime schema CREATE, trigger/function replacement, trigger
disable, source mutation or feed retention rights. These credentials and trusted schema ownership
are part of the contract, not an authorization model supplied by copied tenant keys.

Projection credentials need source-independent feed head/entries SELECT, checkpoint SELECT/INSERT/
UPDATE, pointer SELECT/INSERT/UPDATE and the output rights their reducers' writes need.
Activation additionally needs `UPDATE(singleton)` on `feed_head` for native `FOR UPDATE`; grant no
update rights on position, identity, protocol or transaction columns. The singleton check permits
only `true`. Projection credentials can change technical progress and must be trusted for that
role. Runtime readers need only selected output/pointer SELECT.

Retain source facts, feed copies, feed identity and source bindings for feed lifetime. Changed
bindings/key encodings or PostgreSQL major upgrades require a reviewed compatibility migration or
a new feed identity and controlled bootstrap. Keep owned migrations. Before 1.0, a release may
change the feed's stored format without reading feed rows stored by an earlier Gloaming version.

This makes the feed final for personal data: the triggers refuse to
[change](../tests/Behaviour/Feed/FeedReadBehaviour.cs) or
[truncate](../tests/EventSourcingPostgres.Tests/FeedTests.cs) the source rows, and the feed holds a
second copy of every declared column, which must be kept as well. Settle
[erasure](../Gloaming.EventSourcing/README.md#personal-data-in-events) before you install it.

Capture groups a transaction's rows by the native transaction ID it stores in
`feed_head.last_transaction`. A logical restore into another cluster, such as `pg_dump` and
`pg_restore`, copies that ID from the old cluster, and a new transaction in the restored cluster
can receive the same ID. Its rows would then join the head position, and every projection whose
progress has already reached that position would skip them for good. After a logical restore,
and before source writers resume, commit this statement as the migration owner, with the
installed schema substituted:

```sql
UPDATE "feed".feed_head SET last_transaction = pg_catalog.pg_current_xact_id() WHERE singleton;
```

The stored ID then belongs to the restored cluster, and no later transaction receives it. A
physical copy, such as a base backup or a replica, continues the original transaction IDs and
needs no step.

## Reads and turns

```csharp
var feed = new PostgresEventFeed(location);
var limits = new FeedLimits(128, 2 * 1024 * 1024);

await using var connection = await dataSource.OpenConnectionAsync(token);
var page = await feed.ReadAsync(connection, null, FeedCursor.Start(location.FeedId), limits, token);
// Persist page.Next.Value only after the consuming operation has accepted this page.

await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
var generation = new ProjectionGeneration("balances", "2026-v2", "balances-reader-v2");
var turn = await feed.ProjectNextAsync(transaction, generation, new BalancesProjection(), limits, token);
if (turn.Status == ProjectionTurnStatus.Applied)
    await transaction.CommitAsync(token);
else
    await transaction.RollbackAsync(token);
```

Turns and activation require an open Npgsql transaction at `ReadCommitted`: each statement then
reads the latest commits, which the catch-up check and the head fence rely on. Another isolation
level or driver throws `InvalidOperationException`. A read may run outside a transaction or inside
one of the caller's own on that connection that has not captured feed rows; otherwise it throws
`InvalidOperationException`. The feed's SQL sets no timeout of its own: it takes the connection
string's `Command Timeout`. An EF context's command timeout does not apply to it, so a consumer
that bounds both sets both.

Just before the reducer runs, a turn sets the savepoint `gloaming_feed_reducer`; the statement that
advances the checkpoint releases it. A reducer must not end the turn's transaction. If it did, with
or without beginning another, or released this savepoint or an earlier one, or rolled back to an
earlier one, the turn throws `InvalidOperationException` and the checkpoint does not advance; what
the reducer committed stays committed. A reducer that rolls back to `gloaming_feed_reducer` itself
only discards its own output, and the turn doesn't notice that. A turn that throws before the
checkpoint advances, as when its reducer throws, leaves the savepoint open: roll back, as after
every exception. The
[EF projection runner](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#committed-feed-projection-runner)
refuses a reducer that commits or rolls back with its own message, before its save.

A transaction advisory lock per feed, projection and generation excludes competing turns and the
same generation's activation; a competitor returns `Busy` at once, and a hash collision can cause
extra `Busy` results. There is no FIFO. A running turn does not block source writers. Activation
locks the head row `FOR UPDATE`, which waits for every in-flight capturing writer and holds new
ones until the caller's transaction ends.

`EventStore.AppendAsync`
[admits](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission) only payloads
of at most 64 containers, so the rows it writes fit the envelope's nesting bound, and at most the
events table's budget of JSON text, 1 MiB unless set. PostgreSQL renders a stored `jsonb` payload
with a space after each separator and every number in positional form, so the captured payload can
be larger than the text the budget measured: admission lets a number render at most 320 characters
longer than written, so `1e324`, 5 bytes, renders as 325 digits. An envelope also adds the row's
other declared columns to the payload. Choose a byte limit that covers the rendered payloads your
producers write plus those columns; for the supplied `StoredEventRecord` columns and payloads
without exponent notation, one and a half times the budget plus 2 KiB suffices; exponent notation
renders up to about 55 times as long.
Other writers, including event rows staged directly through EF, are not admitted; the producer
must keep their payloads within the same bounds, which
[`JsonAdmission.Admit` and `JsonAdmission.AdmitSize`](../../Gloaming.Json/README.md) apply, and
bound their other columns, or one row stops every projection at that entry. Envelope bytes are
counted in UTF-8 whatever the database's server encoding. A page can split one original source
transaction; projection atomicity belongs to the selected page.

## Inspect state after an indeterminate commit

After the EF runner throws `CommitNotConfirmedException`, or the caller's own commit of a turn or
activation is not acknowledged, open a fresh connection to the authoritative
PostgreSQL database, not a replica. Run this statement on its own, outside any ambient
transaction, against the known v1 installation. Here `"feed"` is the installed schema
identifier; substitute only the trusted schema from your installation configuration, quoted as an
SQL identifier. Bind `$1` to the exact projection name and `$2` to the exact candidate generation,
both as text parameters. Do not interpolate either value into SQL.

```sql
SELECT a.generation AS active_generation, c.definition AS definition_id, c.cursor
FROM (VALUES ($1::text, $2::text)) AS requested(name, generation)
LEFT JOIN "feed".projection_active AS a ON a.name = requested.name
LEFT JOIN "feed".projection_checkpoints AS c
    ON c.name = requested.name AND c.generation = requested.generation;
```

The query always returns one row from one statement snapshot. `NULL` for `active_generation` means
no active pointer for this projection. `NULL` for both `definition_id` and `cursor` means no retained
checkpoint for this candidate. A checkpoint row means the generation is initialized; its definition
is the retained compatibility identity and its cursor is the retained progress, not an event count.

For a dedicated observer role that can connect to the database, grant only schema `USAGE` and the
column `SELECT` privileges this query needs. The connection and schema selection identify the
installation; the query does not inspect or verify feed identity or protocol from `feed_head`.

```sql
GRANT USAGE ON SCHEMA "feed" TO projection_observer;
GRANT SELECT (name, generation) ON "feed".projection_active TO projection_observer;
GRANT SELECT (name, generation, definition, cursor) ON "feed".projection_checkpoints TO projection_observer;
```

These grants allow reading the listed metadata columns for all projections in this schema. The
query parameters select rows; they do not restrict the role's access.

This plain `SELECT` reads neither the feed head nor event bodies, source tables, or projection
output. It takes no row or advisory locks and needs no write grants. It does not run a reducer,
activate a generation, or retry an operation. `ReadAsync` reads feed facts, not this metadata.

**The result describes current committed state, not the outcome of a particular attempt.** A
matching pointer means the candidate is selected in this snapshot; a different generation may
have superseded a successful cutover. The exception does not carry the attempted page. Without a
trusted prior observation and control of concurrent progress, a checkpoint cannot be attributed to
the call whose commit was not confirmed. A projection turn commits only when it advances the
checkpoint, but an unchanged checkpoint read soon after such a commit does not prove rollback:
the commit may still be in flight. Treat cursor values as opaque; do not order them as strings or
subtract positions to infer lag or activation readiness.

Use the snapshot to inform a separate, authorized decision. A new turn may run the reducer and
write progress; first verify the retained definition matches the intended reducer if the
checkpoint exists. A new activation must use a deliberately chosen expected active generation. It
fences writers and may change the pointer; even `AlreadyActive` is not a read-only check. Grants,
admission, supervision, and retry policy are consumer-owned. Inspection does not establish the
outcome of external effects or a traffic cutover.

The [shared feed suite](../tests/Behaviour/Feed/FeedProjectionBehaviour.cs) exercises the query with
those grants after faults before and after the provider commit; the
[PostgreSQL feed tests](../tests/EventSourcingPostgres.Tests/FeedTests.cs) and
[recovery tests](../tests/EventSourcingPostgres.Tests/FeedRecoveryTests.cs) cover transaction
grouping, writer fencing and source writes from native sessions without Gloaming, including
the death of a writer's or a turn's session. The
[reducer transaction tests](../tests/EventSourcingPostgres.Tests/FeedReducerTransactionTests.cs)
cover a reducer that ends or replaces the turn's transaction. The
[native consumers](../tests/Fixtures/EventFeed/README.md) demonstrate two reducer/key shapes.

## Not supported

- Online source-set expansion, prefix trimming, automatic expiry, feed removal and automated
  retention of old generations.
- A skip or dead-letter cursor and automatic retry of a failed turn.
- Traffic orchestration around a generation cutover.
- An RLS configuration of the feed or its sources: none is certified, and installation refuses an
  RLS source.
- Capture of undeclared columns, or of a whole row.
- Whole-service bootstrap and business-data import. Backfill builds a secondary generation from
  the fixed sources; it does not deploy a new service, its complete schema or non-event
  business state.
