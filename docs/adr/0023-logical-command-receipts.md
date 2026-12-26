# 0023: Explicit logical command receipts on the caller's transaction

Date: 2026-10-23. Status: Implemented.

## Context

Several HTTP deliveries or operator requests can represent one logical action, and neither a delivery ID
nor an entity ID nor the current progress of a workflow identifies it. A retry after an uncertain commit
must get the original result without a new decision. A claim that commits separately can strand unfinished
work, and a uniqueness check at the commit comes after the business decision that it should have prevented.

## Decision

A receipt store has two explicit operations on the caller's ADO.NET transaction. **Acquire** takes a lock on
the full key of scope, operation and operation ID, and then compares the stored input: equal input returns
the original result, other input conflicts, and without a receipt the caller may decide. **Retain** inserts
one immutable receipt, which the caller commits with its business changes.

- **The lock comes before the read.** PostgreSQL uses a transaction advisory lock, SQL Server an application
  lock owned by the transaction and SQLite its write lock. PostgreSQL and SQL Server require
  `ReadCommitted`, so that the read after the lock sees what the previous holder committed.
- **SQL Server's lock name leaves out the table.** SQL Server resolves several spellings of a name to one
  table, and a hash of the spelling would give that table several locks. Receipt tables in one database
  therefore share the lock space.
- **One text rule holds on every database**, because each store must keep exactly what it compares and
  returns: well-formed UTF-16 without NUL, and no trailing space in a key, which SQL Server ignores when it
  compares. Other text is refused before Acquire can allow execution, and never normalized.
- **Input and result have a size budget.** Receipts are kept for the module's lifetime and read back on every
  replay, so without one an accepted action could store as much as the caller passes. The budget is policy:
  each store sets its own, 1 MiB unless it does, like the [JSON size budget](0034-durable-json-admission.md).
- **One package per database, none with EF**, over the core package `Gloaming.CommandReceipts`. The core
  exists because the three stores share the key, content and conflict types and the sequence of Acquire and
  Retain ([0049](0049-package-boundaries-without-friend-access.md),
  [0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface)). Each store keeps its
  DDL, quoting, lock and type mapping. An EF mapping for migrations is an optional package of its own.
- **The consumer owns the schema** and creates the table from the DDL text or the mapping. A release before
  1.0 may change the table or the lock without reading stored receipts
  ([0037](0037-pre-1.0-distribution.md)).
- **Receipts don't expire.** Removing one ends its duplicate protection, so a time limit would let an old
  action run again.

## Consequences and limits

The library owns the serialization of equal keys, the comparison and the insert. Identity, authorization,
the meaning of the stored text, readers for old results, migrations, the commit and what to do after a
failure belong to the consumer. The [family README](../../src/Gloaming.CommandReceipts/README.md) states each
of these obligations. There is no handler runtime, required registration, host or dependency on Messaging.

- Retain writes at once, so no save guard checks the receipt. A caller that commits after a failed business
  save commits the receipt without its work, and the contract tells callers to commit only when every write
  succeeded.
- The table's primary key refuses a second receipt for one key. Database permissions and row security apply
  to the stores' SQL; EF query filters don't.
- On SQLite an attempt blocks every other writer while its transaction runs, and a deferred transaction
  that read before it acquires fails once another connection has committed.
- A result in a format that the application can't read must fail and never execute the action again.
- Receipts don't cover the replay of an HTTP response, pruning that keeps the protection, atomicity across
  databases or exactly-once external effects.
