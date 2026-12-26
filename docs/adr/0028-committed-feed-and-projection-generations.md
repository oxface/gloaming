# 0028: Committed event feed and projection generations

Date: 2026-10-24. Status: Implemented.

## Context

The history of one stream and the full replay of an aggregate give no complete cursor over many streams.
Allocated IDs, timestamps and the order in which transactions start can skip a late commit or reverse the
order in which streams became visible. A secondary projection needs retained history, progress that commits
with its output, a restart, and a separate choice of the generation that readers see.

## Decision

**The contract is neutral, with one package per database.** The committed feed's contract lives in
`Gloaming.EventSourcing`. `Gloaming.EventSourcing.Postgres` and `Gloaming.EventSourcing.Sqlite` implement it
on the caller's ADO.NET connection and transaction, without EF. As in
[0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface), the sequences of a read,
a turn and an activation are written once, in the abstract `EventFeed`. Without that base, each database and
each style of reducer would repeat the same protocol for commit safety and recovery. A registry of providers
or handlers would only widen the interface.

**A trigger captures each inserted row**, so no writer can bypass the feed by omitting a call. A script that
the consumer reviews and runs in its migration checks a fixed set of sources, copies the existing events and
installs the triggers. Every database renders the declared columns into the same JSON envelope, so a reducer
that reads only the envelope runs on both.

**PostgreSQL gets strict order and pays with a writer lock.** One head row serializes the transactions that
capture events until they end, and the rows of one transaction share a position. Keys are ordered as text in
`C` collation, because the comparison of JSONB depends on the locale.

**SQLite gets a weaker contract** for a single node and for tests: one position per row, no grouping by
transaction, and a turn or activation that holds the one database writer throughout.

**The operations are explicit**: a bounded read, one projection turn, and a conditional activation. The last
two run on the caller's transaction, and the caller commits only an applied turn or a successful activation.
A lock on the generation excludes a second worker. An activation holds the writers and checks that the
generation has caught up before it changes the expected active pointer.

**For reducers that write through EF, a runner owns the turn**: a fresh scope, the transaction, the
reducer's writes, the save, the checkpoint and the commit. It trusts the context's save and reads no output
back, because a stored read would guard only against the consumer's own code
([library test](../conventions/library-design.md#library-test), question 3). It checks the change tracker,
which costs no read, so that a save that left staged writes behind can't advance the checkpoint. A commit
that isn't acknowledged is not retried, because only the stored state tells what happened. A cleanup failure
never hides an acknowledged commit.

## Consequences

- An event that a reducer can't apply stops its projection. Nothing skips it.
- On PostgreSQL a slow source transaction blocks the whole feed; on SQLite a slow reducer blocks every
  writer.
- The feed's order is the order of publication. It is not domain causality and promises no exactly-once
  effects outside the database. The order across streams from before the installation can't be recovered.
- Sources are append-only tables without row-level security. On PostgreSQL the writers need no rights on the
  feed's objects; SQLite has no roles, so any connection that writes the file can change the feed.
- Consumers own the migrations, reducers, workers, credentials, deployment and retention. Readers join the
  active generation and its rows in one statement or one stable snapshot.
- Gloaming adds no DDL at startup, fleet of projections, message runtime, automatic new sources or deletion
  of history. SQL Server has no feed.
- The inline state of an aggregate keeps its own contract
  ([0005](0005-aggregate-writes-and-rebuilding.md)).

The [feed contract](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing/README.md#committed-event-feed-contract),
the [PostgreSQL](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Postgres/README.md) and
[SQLite](../../src/Gloaming.EventSourcing/Gloaming.EventSourcing.Sqlite/README.md) packages and the
[EF runner](../../src/Gloaming.EventSourcing/docs/maintenance.md#run-a-projection) state setup and limits.
