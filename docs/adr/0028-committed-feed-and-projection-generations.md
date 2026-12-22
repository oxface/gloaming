# 0028: Explicit committed feed and secondary projection generations

Date: 2026-10-24. Status: Implemented.

## Context and decision

Bounded per-stream history and explicit full aggregate replay do not provide a complete cursor
over multiple streams. Allocated identities, timestamps and transaction-start order can skip a
late commit or reverse actual stream publication. Two native consumers need retained history,
atomic projection progress, restart and a separately selected visible generation.

The committed feed's contract is database-neutral and lives in the provider-free
`Gloaming.EventSourcing` package. Inside the EventSourcing family, one optional package per
database implements it: `Gloaming.EventSourcing.Postgres` and `Gloaming.EventSourcing.Sqlite`,
each over the caller's ADO.NET connection and transaction and with no EF dependency. As in
[0050](0050-messaging-storage-seam.md), the read, turn and activation sequences are written once in
the abstract `EventFeed` base, whose protected steps each database package implements; there is no
public provider interface and no SQL-dialect layer. SQL Server has no feed.

Capture is a trigger on every database, so no writer bypasses the feed by omitting a call.
Consumer-reviewed migration SQL checks a fixed source set, copies a synthetic baseline and installs
the capture triggers. Each source declares its captured columns and their types, and every
database renders them into one canonical JSON envelope, so a reducer is portable between
databases. On PostgreSQL this record selects strict feed ordering with its transaction writer-lock
cost: a transactional head row serializes capturing transactions until commit or rollback, native
transaction identity groups one transaction's rows at one position, and persisted complete key
text uses `C` collation, avoiding locale-dependent JSONB comparison. SQLite gets a weaker,
documented contract for single-node and test use: one position per captured row with no
transaction grouping, capture that refuses a stream version out of order, and turns and
activations that hold the single database writer for their whole transaction. Neither feed
supports row-level security on its sources.

The public seam consists of an explicit bounded read, one projection turn and conditional
activation, each on the caller's transaction; the caller commits only an applied turn or a
successful activation. A generation lock excludes duplicate workers. The EF package's projection
runner owns, for EF reducers, a fresh consumer-established scope, a ReadCommitted transaction, the
reducer's writes, the native save, the exact checkpoint update and the commit. It trusts the
context's save and reads no output back. It checks only the change tracker, which costs no read,
so that a save left with a staged insert or update pending or detached, or a staged deletion
pending, cannot advance the checkpoint silently. A stored read would guard only against the
consumer's own code ([library test](../conventions/library-design.md#library-test), question 3).
The runner returns a turn's or activation's outcome and throws failures and cancellation after
cleanup, also when cancellation is requested before a turn or activation that commits nothing has
ended. An unacknowledged commit throws `CommitNotConfirmedException` without automatic callback
retry; fresh retained state determines recovery. Poison input stops progress. A cleanup failure
never hides an acknowledged commit, whose result carries it.

Activation fences writers and verifies catch-up before changing an expected active pointer.
Already active is an idempotent observation despite subsequent lag. Consumers qualify output
rows by generation and ownership; readers join pointer and output in one statement or stable
snapshot. Original historical cross-stream commit order cannot be reconstructed during populated
bootstrap.

## Ownership and consequences

The module owns capture, cursor, checkpoint and activation protocol locality. Consumers own source
and output migrations, admission, typed readers, reducer meaning, workers, trusted credentials,
deployment, supervision, mixed-reader migration, draining and retention. Sources are ordinary
append-only tables without RLS, inheritance, partitioning or rules. On PostgreSQL runtime writers
do not own feed objects; fixed security-definer capture runs as a restricted migration owner.
SQLite has no roles, so any connection that writes the file can change the feed. No startup DDL,
projection fleet, message runtime, automatic source expansion or history deletion is selected.

Without the shared base, each database and each reducer style would carry its own copy of the
commit-safety and recovery steps, so the base stays. A registry of providers or handlers would
add interface without removing code, so there is none. The cost is blocking: on PostgreSQL a slow
source transaction holds back the whole feed, and on SQLite a slow reducer blocks every writer.
The feed's order is the order in which commits became visible. It is not business causality,
FIFO delivery or exactly-once effects outside the database. Required inline command aggregates
keep the exact-head contract of
[0005](0005-aggregate-writes-and-rebuilding.md).

The [neutral contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract),
the [PostgreSQL](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md) and
[SQLite](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Sqlite/README.md) packages and the
[EF runner](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.EntityFrameworkCore/README.md#committed-feed-projection-runner)
own supported setup and limits. The [shared feed suite](../../src/Gloaming.EventSourcing/tests/FeedBehaviour/EventSourcing.FeedBehaviour.csproj)
and its [native consumers](../../src/Gloaming.EventSourcing/tests/Fixtures/EventFeed/README.md)
own the executable proofs.
