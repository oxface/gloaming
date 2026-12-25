# 0023: Explicit logical command receipts on the caller's transaction

Date: 2026-10-23. Status: Implemented.

## Context

Several HTTP deliveries or operator requests can represent one logical action. Delivery IDs,
entity IDs and current workflow progress do not identify that action. An uncertain submission
or old compensation retry must recover its original accepted result without making a new decision.
A separately committed claim can strand unfinished work; a uniqueness check only at commit
cannot serialize the preceding business decision.

## Decision

Use independently selected receipt stores with explicit Acquire and Retain operations on the
caller's ADO.NET transaction, one package per database (`Gloaming.CommandReceipts.Postgres`,
`.SqlServer` and `.Sqlite`) over the shared key, content and conflict types in
`Gloaming.CommandReceipts` ([0050](0050-messaging-storage-seam.md#command-receipts-per-database)).
None references EF: an EF caller passes the context's native transaction, a Dapper caller its
own.

Acquire serializes attempts on the full scope/operation/GUID key before comparing retained
input: a transaction advisory lock on PostgreSQL, a transaction-owned exclusive application
lock on the key within the database on SQL Server, and the database write lock on SQLite. Equal
retained input exposes the original opaque versioned result; different input conflicts. A new
accepted decision retains one immutable receipt by inserting it on the same transaction; the
consumer commits it with its business changes. PostgreSQL and SQL Server require a ReadCommitted
transaction, so the read after the lock sees the previous holder's commit.

Every store must keep what it compares and returns exactly, so one text rule applies on every
database: key text, comparison input and result payloads are well-formed UTF-16 with no NUL,
and key text has no trailing space, which SQL Server ignores when it compares. Comparison input
and result payloads are also each at most the store's budget in UTF-8: receipts are retained
for the module's lifetime and read back on every replay, so without it one accepted action could
retain as much as the caller passes. The budget is policy, so each store sets its own, 1 MiB unless
it does, like the [JSON size budget](0034-durable-json-admission.md).
Text outside the
rule is refused before Acquire can grant execution and before anything is stored, never
normalized. The core package holds that rule and, in the abstract `CommandReceiptStore` that
every store derives, the acquire and retain sequence with its read and insert statements; each
store keeps its own table DDL, quoting, lock and type mapping.

The fixed six-column table, ordinal key and input meanings and the documented V1 lock frames are
the current protocol. Each store publishes its table's DDL as text; schema placement, migrations
and deployment stay with the consumer. Before 1.0, a release may change the table or a lock
frame without reading receipts stored by an earlier Gloaming version or coordinating with its
writers; the changelog's breaking changes state the change, and consumers migrate or drain
([0037](0037-pre-1.0-distribution.md)). Rolling writers cannot silently change lock framing.

Retain evidence for module lifetime without an automatic TTL. Explicit owner removal ends
duplicate protection. Consumers must retire admission before removing evidence when repeating
old actions would be forbidden. Result format/readers and sensitive-data policy belong to them.

## Consequences and limits

The library owns same-key serialization, comparison and the receipt insert. Consumers own
authentication and authorization, logical identity, payload meaning, result readers,
connections and transactions, credentials, migrations, commit and failure reconciliation. There
is no handler runtime, chosen serializer, required registration, mandatory host or Messaging dependency.

Retain writes at once rather than staging a tracked row for a later save, so no save guard
checks the receipt: a caller that commits after a failed business save commits the receipt
without its work, and the contract tells callers to commit only when every write succeeded. The
table's primary key rejects a second receipt for one key. Database permissions and row security
apply to the stores' SQL; EF query filters do not.

On SQLite, an attempt blocks every other writer while its transaction runs, and a deferred
transaction that read before acquiring fails closed once another connection has committed.

One behaviour suite proves on each database that concurrent attempts on one key execute once,
equal attempts replay exactly, changed input conflicts, comparison input outside the text rule
or over the size budget is refused before execution and such results before storage, text at
the budget is kept exactly, rollback leaves no receipt,
owner removal reopens a key and key text is ordinal; the PostgreSQL suite also holds the
current V1 lock vector in process and checks the key text rule, and the SQL Server suite holds
one lock for every spelling of a table. The suites kill no process: the database itself
releases a dead session's lock and rolls back its transaction. Unknown result formats must
never cause re-execution. This does not supply HTTP response replay, safe pruning with
permanent protection, cross-database atomicity or exactly-once external effects.

The [family contract](../../src/Gloaming.CommandReceipts/README.md) owns exact setup, the
supported table, failure and deployment obligations.
