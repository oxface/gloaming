# 0014: Bounded explicit durable continuations

Date: 2026-10-12. Status: Implemented.

## Context

A process that waits for replies and operator input outlives the call that started it. Each of its
turns writes two things, the workflow's progress and the next request, and neither may commit
without the other. A repeated start, a redelivered reply and an operator's signal can also reach
one workflow at the same time.

## Decision

Provide the definitions, the contract `IWorkflow<TStart,TState>` and the rules of a turn in
Gloaming.Messaging, and their storage and registration in each database's Messaging package,
without EF ([0050](0050-messaging-storage-seam.md)). No EF workflow package exists: an EF caller
passes its context's transaction. Execute only a saved, typed continuation method. Do not replay an
entry point, interpret a graph or generate a handler harness. Consumers use ordinary C# for
branching and compensation, stable wire names for reply bindings, and explicit typed signal
bindings for external input. Operator recovery is one consumer use of an input pause; the technical
status does not imply business failure.

A module-owned process table, which the consumer's migration creates from the storage package's
DDL text, stores initial input, consumer state and requested operations/semantic outcomes. Its
`(WorkflowType, Id)` primary key is globally unique within a type across tenants; optional
TenantKey is checked on lookups and updates. Scalar Version advances once per accepted turn.

A turn runs on the caller's transaction. It reads and locks the workflow's row, matches the reply
or signal, restores detached state, executes the selected method, writes the row and then inserts
the returned request through the module's `IOutbox`, each at once with SQL. A start that finds no
row inserts it only if the ID is still free. Nothing is staged or tracked, so a turn needs no
`SaveChanges`, and one commit or rollback decides the row and the request together. Direct callers
own commit; in inbox processing the processing step's caller commits with completion. Existing
outbox workers deliver requests. No workflow worker or transport dependency is introduced.

A competing start, reply or signal of the same workflow waits for the open turn's transaction and
then answers as a later call does: an equal start or reply returns the committed progress, a start
with other input or a signal the workflow no longer waits for is rejected, and after a rollback the
waiting operation takes the turn itself, or finds no workflow if the start was rolled back. SQL
Server's locking read and SQLite's write lock wait for an uncommitted start by themselves.
PostgreSQL's locking read cannot see its row, so there a start and a reply or signal that finds no
row take one [advisory lock](0050-messaging-storage-seam.md#postgresql-workflow-start-lock). The
connection's command timeout ([0050](0050-messaging-storage-seam.md#adonet-convention), rule 2) and
any lock timeout of the database's own bound a wait; PostgreSQL sets no lock timeout by default.

When an operation throws, the caller rolls the transaction back; the library sets no savepoint to
undo a turn's writes. The row is written before the request, because for a start only the insert
tells whether it won, and the outbox can still refuse the request for its size. A commit after that
refusal would store a workflow that waits for a request that was never sent. The inbox processing
step rolls a failed handler back to its own savepoint.

## Rejected alternatives

- **A row that EF tracks and a later save writes.** The request is written at once, so a commit
  without the save, or a save after a rollback, would separate the two.
- **Failing the competing operation with a conflict exception.** The answer would depend on timing:
  a concurrent duplicate would fail where a later one returns progress, and in the inbox it would
  use up an attempt. SQLite's writers never overlap, so a caller could not meet that exception
  there.
- **A savepoint around the two writes.** It adds round trips to every turn on a server database,
  and the outbox and due intents rely on the caller's rollback in the same way.
- **A thin EF package over the storage packages.** All it could add is the call to
  `GetDbTransaction()`.

## Consequences

The library removes repeated operation bookkeeping and request enqueue mechanics while leaving
business decisions, Contracts, full outcome validation, producer/tenant/actor admission and
transport wiring explicit. One pending request is supported; intervention requires a consumer
operator signal. Technical execution status is separate from business state.

Writing with SQL and waiting for a competing turn have these accepted costs:

- A turn requires ReadCommitted on PostgreSQL and SQL Server, because it decides on what a
  transaction it waited for committed.
- A waiting operation holds its connection. Two equal starts that both find no row can both run the
  start method; only the stored one's request is sent.
- A transaction that has started a workflow can deadlock with one that signals or replies to it, if
  the starter then needs something the other holds: a workflow the other has started or taken a turn
  on, or a command receipt. PostgreSQL ends one with error 40P01, SQL Server with 1205. A SQL Server
  victim that was acquiring a receipt gets the receipt store's `InvalidOperationException` instead.
  The caller rolls back and retries with its own policy, or uses one workflow per transaction and
  acquires a receipt first.
- On PostgreSQL, replies and signals for one workflow that does not exist run one after another:
  each holds the advisory lock until its transaction ends or rolls back to an earlier savepoint.
- EF interceptors, query filters and save checks don't see the workflow row. Database grants and
  row security do.
- On PostgreSQL a role that starts workflows needs `UPDATE` as well as `SELECT` and `INSERT`,
  because every turn begins with the locking read.
- On SQL Server a start holds a key-range lock until its transaction ends, so it can wait for the
  start of another ID in the same key gap, and two transactions that each start several workflows
  can deadlock (error 1205). The locking check stays, as in inbox intake, because the alternative
  reads a driver error code ([0050](0050-messaging-storage-seam.md#consequences)); the caller's
  retry policy handles 1205.
- On SQLite a turn waits for every other writer, as every SQLite write does
  ([0050](0050-messaging-storage-seam.md#sqlite-limits)).

Definitions use a single persisted version; incompatible changes need explicit migration. JSON
operations retain history indefinitely and have no throughput/pruning claim. The runner is
proven on PostgreSQL, SQL Server and SQLite. Parallel joins, scheduling, deadlines,
cancellation, durable operator signal receipts, replay/graph engines and generic compensation
selection remain deferred.

See the [package-local contract](../../src/Gloaming.Messaging/docs/workflows.md) and [deployment guidance](../../src/Gloaming.Messaging/docs/workflow-deployments.md).
