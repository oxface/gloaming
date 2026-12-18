# Committed event feed and secondary projections

This optional PostgreSQL 18 package is the only Gloaming package that supplies a committed event
feed. Over a fixed set of installed sources, it captures immutable source rows, serves committed
multi-stream reads and explicitly executes bounded transactional secondary projection turns,
which also backfill a new projection generation before it is conditionally cut over. Capture
serializes the writers selected into the feed; see [installation and write cost](#installation-and-write-cost).
It references [Gloaming.EntityFrameworkCore](../../Gloaming.EntityFrameworkCore/README.md), native
Npgsql EF Core and DI abstractions. Provider-free event sourcing, required inline state and
ordinary stream reads do not depend on it.

## Installation and write cost

The consumer owns schemas, migrations, roles and source journal constraints. Create a trusted feed
schema and select a permanent `EventFeedLocation(schema, feedId)`. Pass fixed `EventFeedSource`
bindings to `EventFeedInstallation.Create`, review the returned SQL and execute the complete script
in one native migration transaction. Pause source writers for rollout; installation locks every
source table in schema/table ordinal order before reading history or installing triggers. An earlier
in-flight writer finishes before the migration proceeds. Existing binaries need no feed registration:
the database trigger captures their subsequent inserts too. Startup never installs SQL.

Supported sources are ordinary append-only tables without inheritance, partitioning, RLS or rewrite
rules. The generated install script refuses a source table with any of them when it runs; nothing
checks again at runtime. The feed schema, each source name, schema and table, and the configured
version, stream-key
and event-key column names must be nonblank identifiers of at most 63 ASCII letters, digits or
underscores, starting with a letter or underscore. `EventFeedLocation` and `EventFeedSource`
reject invalid identifiers with an `ArgumentException` for the affected parameter. This rule is
narrower than PostgreSQL's quoted-identifier grammar. Other source columns do not need to follow
it and are still captured as part of the whole row.

One to 32 distinct source bindings each select a complete stream key, a positive native integer
version and the **complete native primary key in its declared order**. Each key-column list must
contain one to eight distinct column names. Keys are nonnullable native text/UUID/integer values.
Baseline history must begin at 1 without per-stream gaps/duplicates. Producers retain responsibility
for valid live stream order and constraints. The feed copies facts; it is not a stream concurrency or
domain validation engine.

Each complete stream-key/event-key JSONB array must satisfy native `pg_column_size <= 512`.
Returned cursors allow up to 16,384 encoded characters, including worst-case key escaping.

Existing history becomes one **synthetic baseline**. Original historical cross-stream commit order
cannot be recovered. Thereafter, the first captured insert updates an ordinary transactional head
row and retains that native write lock until transaction end. All further inserts in the transaction
reuse its position. A competing writer waits; rollback/savepoint rollback removes the associated
counter and copies together. Transaction identity groups work and never orders it. **A slow or
prepared transaction stalls every writer selected into this feed.** Measure that cost under actual
load. Native deadlocks, serialization errors, cancellation and statement timeouts remain producer
failures requiring fresh consumer decisions. No sequence/timestamp completeness watermark is used.

The feed stores the entire native source row as JSONB. Stream/event keys are copied as JSONB arrays;
their rendered JSON text uses `C` collation for ordering and uniqueness, independently
of database locale. Within a position, order is source, complete stream-key text, numeric stream
version, complete event-key text. This is a technical publication order; numeric key components
are ordered as encoded text. Source UPDATE/DELETE/TRUNCATE are refused by installed triggers.

## Runtime grants and retention

Install using a dedicated nonsuperuser migration owner. Capture functions are `SECURITY DEFINER`
with fixed `pg_catalog, pg_temp` search path, fully qualified owned objects, no dynamic SQL and no
PUBLIC execute. Runtime source writers need ordinary source INSERT grants, no feed-table writes
or function ownership. Do not grant runtime schema CREATE, trigger/function replacement, trigger
disable, source mutation or feed retention rights. These credentials and trusted schema ownership
are part of the contract, not an authorization model supplied by copied tenant keys.

Projection credentials need source-independent feed head/entries SELECT, checkpoint SELECT/INSERT/
UPDATE, pointer SELECT/INSERT/UPDATE and their selected output rights. Activation additionally needs
`UPDATE(singleton)` on `feed_head` for native `FOR UPDATE`; grant no update rights on position,
identity, protocol or transaction columns. The singleton check permits only `true`. Projection
credentials can change technical progress and must be trusted for that role. Runtime readers need
only selected output/pointer SELECT.

Retain source facts, feed copies, feed identity and source bindings for feed lifetime. Changed
bindings/key encodings or PostgreSQL major upgrades require a reviewed compatibility migration or
a new feed identity and controlled bootstrap. Keep owned migrations. Before 1.0, a release may
change the feed's stored format without reading feed rows stored by an earlier Gloaming version.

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

## Explicit reads and turns

```csharp
// The factory establishes required operation context before resolving ReportingDatabase.
var feed = new PostgresEventFeed<ReportingDatabase>(scopeFactory, location);
var limits = new FeedLimits(128, 2 * 1024 * 1024);
var page = await feed.ReadAsync(FeedCursor.Start(location.FeedId), limits, token);
// Persist page.Next.Value only after the consuming operation has accepted this page.

var generation = new ProjectionGeneration<ReportingDatabase>(
    "balances", "2026-v2", "balances-reader-v2",
    async (db, selectedGeneration, facts, cancellation) =>
    {
        // Decode consumer-owned aliases/schema/body, select complete ownership keys,
        // and stage only rows qualified by selectedGeneration. No SaveChanges here.
        await ApplyBalancesAsync(db, selectedGeneration, facts.Events, cancellation);
    });
var turn = await feed.ProjectNextAsync(generation, limits, token);
```

The feed's own SQL (`ReadAsync`, the checkpoint statements of `ProjectNextAsync` and
`ActivateAsync`, and the projection output verification) runs on the resolved context's Npgsql
connection and takes that connection string's `Command Timeout`; EF's command timeout doesn't
apply to it. The output rows a callback stages are saved by EF's `SaveChanges`, so that save, and
any EF query a callback runs, still takes EF's command timeout. A consumer that bounds both sets
both.

`ReadAsync` uses one statement snapshot of committed head and entries. A cursor contains the full
ordering tuple or an end-of-head fence and the immutable feed identity. `Parse` restores returned
values; accepting arbitrary caller-chosen progress can skip facts and grants no authority. Reads
bound the returned count and native UTF-8 JSON envelope bytes: `FeedLimits` accepts 1 to 4,096
events and 1 byte to 16 MiB (16,777,216 bytes) and throws `ArgumentOutOfRangeException` outside
those ranges. Reads use one metadata lookahead. Envelope bytes are counted in UTF-8
whatever the database's server encoding.
An oversized first event throws `FeedEventTooLargeException` with its retained identity/required
size and no progress. Key/protocol metadata, database CPU/memory and callback duration are separate
from that output bound. Captured envelopes support at most 65 nested containers: a 64-level
payload plus its whole-row wrapper. Deeper retained envelopes fail with `JsonException`. The
page byte budget is independent of this nesting bound.

`EventStore.AppendAsync` and the required-inline-state save guard
[admit](../Gloaming.EventSourcing.EntityFrameworkCore/README.md#payload-admission) only payloads
of at most 64 containers, so the rows they write fit the nesting bound, and at most the events
table's budget of JSON text, 1 MiB unless set. PostgreSQL renders a stored payload with a space
after each separator and every number in positional form, so the captured payload can be
larger than the text the budget measured: admission lets a number render at most 32 characters
longer than written, so `1e35`, 4 bytes, renders as 36 digits. An
envelope also adds the row's other columns to the payload. Choose a byte limit that covers the
rendered payloads your producers write plus those columns; for the supplied `StoredEventRecord`
envelope and payloads without exponent notation, one and a half times the budget plus 2 KiB
suffices. The page limit is at most 16 MiB, so an events table budget above about 10 MiB can
admit events no page holds; with exponent notation, which renders up to about 7.6 times as
long, a budget above about 2 MiB can.
Other writers, including EF saves that bypass the guard,
are not admitted; the producer must keep their payloads within the same bounds, which
[`JsonAdmission.Admit` and `JsonAdmission.AdmitSize`](../../Gloaming.Json/README.md) apply, and
bound their other columns,
or one row stops every projection at that entry. Consumer payload readers and projection
serializers retain their own limits.
A page can split one original source transaction; projection atomicity belongs to the selected page.

Every projection turn owns a fresh scope/context and native ReadCommitted transaction. Ambient
transactions, already open connections and pretracked/enlisted/current-transaction
contexts are unsupported. Factories must return a context whose native connection is closed. The first
turn creates progress at Start. A turn that finds no events while its progress is already at
the head does not update the checkpoint and commits nothing, returns `NoWork` and cannot return
`Indeterminate`; idle polling adds no checkpoint row versions. The consumer must provide an empty
generation-qualified target and never reuse a generation name. A retained different definition
identity fails before callback; the identity is a consumer compatibility assertion, not a code
hash or proof of business meaning.

A cooperative transaction advisory lock excludes competing turns for the same feed/projection/
generation; a hash collision can cause extra `Busy` results. There is no FIFO. The callback stages
selected output changes; the operation saves them, advances the exact checkpoint and commits both
together. It may run again after rollback. Callbacks must not save, clear/disconnect staged changes,
replace/commit transactions, append source facts, mutate technical progress, independently commit
or perform external effects. Ordinary EF saves during callback are rejected. A callback that
replaces the transaction, commits, rolls back or disposes it through EF or natively, or closes the
connection fails the turn afterward with `The callback replaced or completed the owning
transaction.` The check is [`ParticipationTransactions.Current`](../../Gloaming.EntityFrameworkCore/README.md)
at `Pinned`, plus the connection identity, and shares that check's limit: Npgsql reuses a native
transaction object for the next transaction begun natively on the connection, so a callback that
ends the transaction and natively begins another passes. The module cannot undo effects from
unsupported callback behavior or enforce arbitrary consumer output schemas. Consumer
reducers/readers own aliases, upcasting and admission.

The owned save detects pending/suppressed writes and verifies each selected row/deletion against
native stored values before checkpoint advancement. Selected scalar values must survive the save
composition; native store-generated values may be assigned during save. Verification adds one
native read to a turn that stages output, split into further reads only when the selected values
need more than 32,767 parameters. Each selected value is bound as the save binds it and cast by
PostgreSQL to its mapped column type, and its JSON form (`to_jsonb`) is compared with that of the
stored value. A value therefore matches as its column stores it, such as a timestamp at
microsecond precision or a `numeric(p,s)` value at its scale. Numbers compare by value (floating
point at the default `extra_float_digits`) and JSON by content; strings and other values compare
exactly, so a nondeterministic column collation does not make two different strings match. A
selected key that matches more than one stored row fails. A deployed column that rounds further
than its mapped type, such as `timestamptz(3)` mapped as `timestamptz`, fails verification for
values it rounds. Projection credentials require output SELECT as well as selected write rights.
That SELECT must have unfiltered native visibility for every selected output key; output RLS or
other security filtering is unsupported. A hidden row cannot serve as evidence that a selected
deletion reached storage. Consumers own and review these native visibility/grant assumptions.
Reducers must bound their own fan-out; event-page limits do not bound how many output rows consumer
code stages. Other save preparers may add effects but must preserve these projected values.

Selected output supports ordinary single-table EF entities with primitive numeric/boolean/character
values, enums, strings, Guid, decimal, native date/time values, byte arrays and JsonElement. Bytea
snapshots are independent and compare by content. Insert defaults exempt only unspecified/temporary
or ignored values; explicit values and existing-row updates remain protected. Identity keys and
computed columns receive their operation-specific native generation rules. Owned/complex/inherited/
split/shared or alternate view/query/function read mappings, arbitrary CLR objects, other arrays and
conditional update-generation modes are rejected before the owned save. Consumers may use simpler
scalar outputs or prove a separate adapter rather than treating an unsupported mapping as
successful progress.

Poison input, native constraint/checkpoint/save failures or cancellation stop progress and dispose
the scope. Once commit starts, missing acknowledgment returns `Indeterminate`;
[inspect retained state](#inspect-state-after-an-indeterminate-commit)
before deciding whether to resume. Never automatically repeat external work. An acknowledged result
stays known if cleanup fails; `Error` retains cleanup diagnostics. Check both result status and error.
Read-only native failures remain exceptions. Hosts own polling, supervision and retry presentation.

## Backfill and visible generation

Build another generation from Start while the current output remains readable. Every output key
includes projection generation and complete ownership keys. `ActivateAsync(name, candidate,
expectedActiveGeneration)` excludes that candidate's projector, fences source writers using the
head row and checks that no retained fact remains after its checkpoint. A lagging candidate returns
`NotCaughtUp`; a stale expected pointer returns `Conflict`. An already active candidate returns
`AlreadyActive` even after later appends. Successful pointer commit returns `Activated`; missing
commit acknowledgment returns `Indeterminate`; [inspect the current pointer](#inspect-state-after-an-indeterminate-commit)
before deciding whether to retry cutover.

Readers join the pointer and generation-qualified output in **one SQL statement**, or use an
explicit stable snapshot for both. Separate pointer/read queries can race cutover. Appends after
activation introduce ordinary eventual lag. Continued old workers can change their old rows only;
they never select the visible generation. This depends on cooperative reducers qualifying outputs.
Generationless old readers need a consumer-owned reader migration or pause. Retain old outputs
until their readers/workers drain; remove an inactive pointer/checkpoint/output only through reviewed
consumer maintenance after draining workers.

The [native consumers and process host](../tests/Fixtures/EventFeed/README.md) demonstrate two
different reducer/key shapes and source writes from native sessions without Gloaming. This is secondary
eventual state; it does not weaken the required exact-head inline command aggregate.

## Inspect state after an indeterminate commit

After `ProjectNextAsync` or `ActivateAsync` returns `Indeterminate`, open a fresh connection to the
authoritative PostgreSQL database, not a replica. Run this statement on its own, outside any ambient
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
have superseded a successful cutover. `Indeterminate` does not return the attempted page. Without a
trusted prior observation and control of concurrent progress, a checkpoint cannot be attributed to
the call that returned `Indeterminate`. A projection turn commits only when it advances the
checkpoint, but an unchanged checkpoint read soon after `Indeterminate` does not prove rollback:
the commit may still be in flight. Treat cursor values as opaque; do not order them as strings or
subtract positions to infer lag or activation readiness.

Use the snapshot to inform a separate, authorized decision. A new `ProjectNextAsync` call may run
the reducer and write progress; first verify the retained definition matches the intended reducer
if the checkpoint exists. A new `ActivateAsync` call must use a deliberately chosen expected active
generation. It fences writers and may change the pointer; even `AlreadyActive` is not a read-only
check. Grants, admission, supervision, and retry policy are consumer-owned. Inspection does not
establish the outcome of external effects or a traffic cutover.

The [PostgreSQL recovery tests](../tests/EventSourcingPostgres.Tests/FeedRecoveryTests.cs) exercise
the query with those grants after faults before and after the provider commit.

## Not supported

- Online source-set expansion, prefix trimming, automatic expiry, feed removal and automated
  retention of old generations.
- A skip or dead-letter cursor and automatic retry of a failed turn.
- Traffic orchestration around a generation cutover.
- An RLS configuration of the feed or its sources: none is certified.
- Whole-service bootstrap and business-data import. Backfill builds a secondary generation from
  the fixed sources; it does not deploy a new service, its complete schema or non-event
  business state.
