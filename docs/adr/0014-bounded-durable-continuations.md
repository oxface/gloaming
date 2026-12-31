# 0014: Durable continuations

Date: 2026-10-12. Status: Implemented.

## Context

A process that waits for replies and operator input outlives the call that started it. Each of its
turns writes two things, the workflow's progress and the next request, and neither may commit
without the other. A repeated start, a redelivered reply and an operator's signal can also reach
one workflow at the same time.

## Decision

A workflow stores its state and the stable name of the typed handler that continues it. A reply or a
signal runs only that handler. Gloaming replays no entry point, interprets no graph and generates no
handler. Branching and compensation are ordinary C# code of the consumer. A pause for input waits for
a typed signal, which can stand for an operator's retry; it doesn't mean that the business operation
failed.

`Gloaming.Messaging` holds the definitions, the contract `IWorkflow<TStart,TState>` and the rules of a
turn, and each database's Messaging package their storage, without EF
([0050](0050-messaging-storage-seam.md)). There is no workflow worker: the outbox and the inbox carry the
requests and replies. The table is the module's own, created by the consumer's migration. An ID is unique
within its workflow type across tenants, and a tenant key is part of every lookup.

A turn runs on the caller's transaction. It locks the workflow's row, runs the handler, writes the row and
then enqueues the returned request through the module's `IOutbox`, each at once with SQL. One commit or
rollback therefore decides the row and the request together, and a turn needs no `SaveChanges`.

**A competing operation waits** for the open turn's transaction and then answers as a later call does: an
equal start or reply returns the committed progress, and other input or a signal that the workflow doesn't
wait for is refused. After a rollback it takes the turn itself, or finds no workflow if the start was rolled
back. A reply or signal waits before its handler runs. A start waits no later than its insert. Its handler
can run before that wait: on PostgreSQL when the other start hasn't committed as this one reads, and on SQL
Server only when both read before either inserted. SQLite takes the write lock before it reads, so there the
later start has waited before its handler runs. If a handler that runs before the wait throws, or its turn
is refused, the start fails at once, for its own reason. Repeated with equal input after the other start
commits, it returns the progress.

**PostgreSQL needs a lock of its own for a start**, because its locking read can't see a row that another
transaction has inserted and not committed. A start takes an advisory lock inside its insert, and a reply or
signal takes the same lock only when its read finds no row, and then reads again. Taking it before every
read was rejected: the second of two equal starts would wait before its handler runs, and every turn would
pay for a lock that only a missing row needs. SQL Server's locking read and SQLite's write lock wait for the
uncommitted start by themselves. The lock's key comes from PostgreSQL's own text hash and not from the
SHA-256 frame of the [command receipts](0023-logical-command-receipts.md), because sharing that frame would
need a new public member or dependency. A collision only makes two transactions wait for each other.

**The row is written before the request**, because for a start only the insert tells whether it won. The
turn is checked before the first write, the request's size included where the outbox's `Admit` checks it, as
Gloaming's outboxes do. The enqueue can still fail after the row is written, for example because the
database refuses the insert, and a commit after that would store a workflow that waits for a request nobody
sent. So when an operation throws, the caller rolls back.

## Rejected alternatives

- **A row that EF tracks and a later save writes.** The request is written at once, so a commit
  without the save, or a save after a rollback, would separate the two.
- **Failing the competing operation with a conflict exception.** The answer would depend on timing:
  a concurrent duplicate would fail where a later one returns progress, and in the inbox it would
  use up an attempt. SQLite's writers never overlap, so a caller could not meet that exception
  there. It would fail every competing operation, also one whose own turn is valid. Whether a start that
  fails for its own reason throws or returns the progress depends on timing too. That is accepted: it
  takes equal starts with different results, and waiting and reading again after a failure would add a
  branch for that rare case.
- **A savepoint around the two writes.** It adds round trips to every turn on a server database,
  and the outbox and due intents rely on the caller's rollback in the same way.
- **A thin EF package over the storage packages.** All it could add is the call to
  `GetDbTransaction()`.

## Consequences

The library takes over the bookkeeping of repeated operations and the enqueueing of requests. Business
decisions, message contracts, the check of who may answer and the transport stay with the consumer. The
[workflow guide](../../src/Gloaming.Messaging/docs/workflows.md) has the protocol, the errors and the
[limits](../../src/Gloaming.Messaging/docs/workflows.md#limits), and
[workflow deployments](../../src/Gloaming.Messaging/docs/workflow-deployments.md) how to change a running
workflow.

- A turn on PostgreSQL and SQL Server requires `ReadCommitted`, because it decides on what the transaction
  it waited for has committed.
- A waiting operation holds its connection. The connection's command timeout and the database's own lock
  timeout bound the wait. Two equal starts can both run the start handler; only the stored one's request is
  sent.
- A transaction that has started a workflow can
  [deadlock](../../src/Gloaming.Messaging/docs/workflows.md#guaranteed-protocol-and-integration-obligations)
  with one that signals or replies to it, if the starter then needs something that the other holds. The
  caller rolls back and retries.
- On PostgreSQL, replies and signals for one workflow that doesn't exist run
  [one after another](../../src/Gloaming.Messaging/Gloaming.Messaging.Postgres/README.md#waits), and a role
  that starts workflows needs `UPDATE` as well, because every turn begins with the locking read.
- On SQL Server a start holds a key-range lock, so it can wait for the start of another ID, and two
  transactions that each start several workflows can deadlock. The lock stays for the
  [same reason as in inbox intake](0050-messaging-storage-seam.md#consequences).
- On SQLite a turn waits for every other writer, as
  [every SQLite write does](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits).
- EF interceptors, query filters and save checks don't see the workflow row. Database grants and row
  security do.
- A definition has one stored version, and nothing migrates the stored state. The stored operations of a
  workflow grow with every request and are never pruned.
- Parallel requests, scheduling, deadlines, cancellation, a stored identity for signals, replay and a graph
  engine are not covered.
