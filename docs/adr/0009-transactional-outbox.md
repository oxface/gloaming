# 0009: Transactional outbox

Date: 2026-10-08. Status: Implemented.

## Context

A module's outgoing work must commit with its business changes, without a universal unit of work
or a transaction shared across modules. Publication can't join that transaction: the acceptance by a
transport and the write that records it never commit atomically, and a transaction held across network
work holds its locks that long.

A count of claims includes abandoned claims and uncertain completions, so it is no budget for failed
publications. An unconditional write after a failure could overwrite a successor's claim. A stored row can
hold values that the envelope rejects, for example written with other SQL. Such a row fails every time and
must neither retry forever nor block the messages behind it, while a failing provider, database or commit
says nothing against the message.

## Decision

### Module-owned enqueue

Each module owns its outbox table, its message contracts and its transactions. Enqueue inserts the row at
once on the transaction that the caller passes, so business changes, events and outgoing work share one
commit. It needs no unit of work, `DbContext` or event package. Modules commit independently, so a module
can later become a service without a distributed transaction. The packages are those of the
[Messaging storage seam](0050-messaging-storage-seam.md). Transports, routes and confirmations are the
consumer's code.

### Claim, publish, complete

A dispatch claims up to as many messages as the caller asks for, from one through 1,000
(`MessagingStorageRules.MaxDispatchBatchSize`), and commits the claim with a lease, calls the publisher once
for each message outside any transaction, and then records the outcomes in short transactions, the completions
apart from the failures. One message at a time is the size 1 of the same operation. The [outbox
guide](../../src/Gloaming.Messaging/docs/outbox.md#dispatch) describes the steps and results.

**The lease token is the fence, and expiry only permits a successor.** Every claim writes a new token, so a
matching token proves that nobody has claimed the row since. A slow publisher can therefore record its
outcome after the lease has expired, as long as no successor has claimed the message. Once one has, the late
outcome changes nothing.

**A publication gets three quarters of the lease.** Then the publisher's token is cancelled, and a publisher
that honours it is recorded as failed. Without that limit, a publisher slower than the lease would be
published again at every expiry, ahead of later work, and no policy would be asked. The last quarter leaves
time to record the outcome before the row can be claimed again.

**A lease is at most 30 days** (`MessagingStorageRules.MaxLeaseDuration`), and a dispatcher with a longer one
is refused. The publication's deadline is a part of the lease, and a .NET timer takes no delay above about 49
days, so without a limit a long lease could have no deadline. Setting the timer again until a later deadline
was rejected: it needs a timer class of its own, whose callback can run while a dispatch ends.

**After the publisher has returned or thrown, the caller's token no longer applies.** Cancelling the write
can't undo the outcome and would only make it uncertain. Shutdown waits for these writes, each bounded by
its command timeout.

**The messages of a batch share one lease token and one deadline, and their publications overlap.** With a
transport that takes time to confirm each message, a batch waits about as long as its slowest one. Each time
it records outcomes, the completions commit together, and the failures after them in a transaction of their
own, so a failure that can't be recorded undoes no completion. At the deadline or a cancellation the
dispatcher records what it knows before it waits for the calls that still run. Overlapping calls need a
publisher that allows them, which the library can't check, so a size above one is the caller's choice.

**Batches must not deadlock over the messages that they share**, because the database would end one of them,
and its messages would be published again. On PostgreSQL a batch records its completions and its failures in the
order of the message IDs. On SQL Server one command completes one message after another: a single `UPDATE` of
all of them would keep the lock of a row that it had to wait for, also when the row turns out to be a
successor's. [Retention](0050-messaging-storage-seam.md#consequences) waits for no message.

### Failure accounting and results

The row counts claims and failures separately. The consumer's policy decides between a retry after a delay
and a dead letter; without a policy a failed publication is retried without end. An exception from the
publisher doesn't prove that the transport refused the message.

**A result means that the outcome is known, and an exception means that it isn't.** A recorded failure and a
lost claim are results. A failure or a completion that could not be confirmed is in an exception that carries
the message IDs and the original errors. Nothing repeats such a write or compensates it, because it may have
committed. A claim whose commit could not be confirmed is an exception too: nothing was published, and a claim
that was written expires with its lease.

**A dispatch reports its messages apart.** Its result counts them by outcome. When a write could not be
confirmed, one exception names each message concerned with its errors and counts the outcomes that are
confirmed.

**An exception of the host's logger or of a telemetry listener is thrown after the outcomes are recorded**,
the first one of several, and never in place of the exception for an unconfirmed write. A listener that throws
as a publication starts keeps the message from the publisher, and with a size above one, a listener that
throws as the batch's span starts keeps all of its messages from the publisher. Their claims expire.

**The claim commits before the envelope is rebuilt.** A row that no longer forms an envelope then fails under
its own fence instead of rolling back at the head of the queue. It is dead-lettered at once, without
publisher or policy, because the same stored values fail on every claim.

**The hosted worker goes on after every exception**: it logs, waits and polls again. A worker that stopped
the host would spread one database's fault to every worker of a modular host without making the outcome any
more certain. The cost is that a completion that stays broken
[publishes the first messages again and again](../../src/Gloaming.Messaging/docs/outbox-recovery.md#accounting-and-completion-faults-supervision),
without using up a failure budget, as a supervisor that restarts the host would. An exception of the host's
logger doesn't stop the worker either.

The worker dispatches one message at a time unless it is given a batch size. With a size above one it also
waits after a batch that published nothing and recorded a failure, so that it doesn't record failures across
the whole backlog while a transport is down.

### Dead letters and operator redrive

Operators list dead letters of one route without payload or tenant data, and redrive one on the caller's
transaction. A redrive applies only at the revision that the operator observed, so a stale request can't
reopen a later dead letter. It resets only the count since the last redrive and keeps the lifetime evidence.
A page's cursor is bound to its table, route and filter, so it can't continue another list. The inbox has a
recovery contract of its own ([0010](0010-durable-inbox.md)), and there is no generic queue protocol.

Consumers own the classification of failures, the budgets, the authority of operators and the audit.

## Consequences

- Delivery is at least once under a stable message ID, and receivers deduplicate. A late publication can
  still be accepted after a successor's dead letter or a redrive: the fence protects only the row. A crash or
  a failed completion can repeat the publications of a whole batch.
- A limit on failures caps recorded failures and not executions.
- Dispatch reads and changes the messages of every tenant in the table, and column grants don't enforce the
  protocol.
- Every dispatcher and operator of one outbox runs the same Gloaming release, and a release before 1.0
  promises nothing about stored rows ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).
- One dispatcher per database is the supported setup
  [on SQLite](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits), and SQL Server needs
  the [published indexes](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#keep-these-indexes).
- The order is a preference and not FIFO, and the overlapping publications of a batch promise none. Editing a
  payload, replaying a completed message, renewing a lease and exactly-once effects are outside the decision.
  [Retention](../../src/Gloaming.Messaging/docs/outbox-retention.md) of completed rows is a separate
  operation.

The [recovery guide](../../src/Gloaming.Messaging/docs/outbox-recovery.md) has the policy, the counts, the
exceptions, the redrive and the grants.
