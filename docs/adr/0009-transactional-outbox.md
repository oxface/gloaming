# 0009: Transactional outbox

Date: 2026-10-08. Status: Implemented.

## Context

A module's outgoing work must commit with its business changes, without a universal unit of work
or a transaction shared across modules. Publication cannot join that transaction: external
acceptance and the completion write never commit atomically, and a transaction held across network
work holds its locks that long. A claim count includes abandoned claims and uncertain completions,
so it is no publication-failure budget, and an unconditional retry write could overwrite a
successor's claim. Privileged SQL can retain values that current envelope admission rejects; that
deterministic failure must not roll back every claim, retry forever by default or stall the lane,
while provider, storage and commit failures are no evidence against the envelope.

## Decision

### Module-owned enqueue

Each module owns its store key, its outbox table (from its storage package's DDL, in its own
migrations), its business contracts and its transactions. Enqueue inserts the row at once on the
transaction the caller passes, so business changes, events and required aggregate state where
applicable, and outgoing work share one commit; the caller commits only when every write
succeeded. No Gloaming unit of work, DbContext or event package is required. Modules commit
independently, keeping a future service boundary open without a distributed transaction.
Contracts, storage packages, the EF adapter and Hosting form the
[Messaging storage seam](0050-messaging-storage-seam.md); there is no SQL dialect, lease repository
or provider interface. Transports, routes, confirmations and acknowledgements are consumer source.

### Claim, publish, complete

Dispatch takes an open connection without a transaction and begins its own short transactions.
The claim commits a fresh lease token, a database-time expiry and the Attempts and Revision
increments before publication; competing dispatchers skip a claimed row, by each database's own
locking (0050). Selection is best effort, optionally limited to
[selected routes](../../src/Gloaming.Messaging/docs/route-selection.md), and not FIFO.

Publication runs outside any transaction and holds no lock. Three quarters of the lease after the
claim began, the dispatcher requests cancellation of the publisher's token; a budget already spent
cancels it at once, and one longer than the timer limit (about 49.7 days) sets no deadline. The
cancellation is a request, not a charge. A publisher that honours it by throwing
`OperationCanceledException` is recorded as a failure (`TimeoutException`) by fenced accounting,
like any publication failure: the policy decides, and the result is `FailureRecorded` when the
fence holds. When the fence is gone, a valid decision is dropped, nothing is charged and the result
is `ClaimLost`. A policy that throws or returns no valid decision surfaces as
`OutboxFailureAccountingException`, whether or not the fence holds, and nothing is charged. So a
cooperating publisher slower than the lease is charged and retried by policy instead of republished
on every expiry ahead of later work; the last quarter leaves time to record the outcome before the
row can be claimed again.

The lease token is the fence; expiry only permits a successor. Every claim writes a fresh token, so
a matching token proves that no successor has claimed the row. Completion is one UPDATE on identity
and token; the published recovery-state check allows a token only on an undispatched,
non-dead-lettered row. Failure accounting is one UPDATE under the same predicate, in its own short
transaction. The claim returns the failure counts the policy needs: nothing changes them while the
row carries the token. A statement that waits on a successor's uncommitted claim evaluates the token
against the row that claim commits. A publisher that ignores its token can outlast the lease: its
outcome still commits while no successor has claimed the row. Once one has, the late outcome
changes nothing and returns `ClaimLost`, and the successor may publish again.

### Failure accounting and results

Attempts counts committed claims. The row also keeps lifetime and since-retry failure counts,
a monotonic revision, a safe last-failure code and time, `dead_lettered_at` and redrive evidence. A
scoped `IOutboxFailurePolicy<TStore>` decides synchronously between a nonnegative delayed retry and
a dead letter; without one, retry continues at `RetryDelay` with `publication-failed`. An observed
exception does not establish transport rejection; lost responses, cancellation and process death
keep their uncertainty.

A recorded failure is a result: `FailureRecorded` once it commits under the fence, or `ClaimLost`
if the fence was gone, logged once. An exception means no durable outcome is known. The claim
commits before the envelope is rebuilt through current [admission](0034-durable-json-admission.md).
A row that cannot be rebuilt has no envelope or publisher observation to classify, so it is
dead-lettered with `materialization-failed` under the same fence, without the publisher or policy,
and returns `FailureRecorded`.

`OutboxFailureAccountingException` carries the MessageId, the publisher or rebuild error as its
inner exception and the accounting error; accounting is unconfirmed, not necessarily uncommitted,
and is neither repeated nor followed by a lease release. `OutboxCompletionException` reports
unconfirmed completion after the publisher returned, with the MessageId and the original error; it
never invokes publication policy, consumes the budget, dead-letters or writes a compensation. The
caller's token governs the claim and the publisher. Once the publisher has returned or thrown,
completion and accounting ignore it: cancelling them cannot undo the outcome and would only make it
uncertain, so shutdown waits for these bounded writes and the host's shutdown timeout still ends the
process.

The optional sequential worker invokes the same operation in fresh scopes; it applies no
migrations, activates no producer publication and discovers no modules. After `FailureRecorded` or
`ClaimLost` it polls at once, as the recorded delay holds back that message, not the lane. On
either exception it logs a critical diagnostic naming the MessageId, waits its failure delay and
polls again in a fresh scope, as after any other exception: unless the unconfirmed write
committed after all, the message keeps its lease until expiry, and the host's other workers keep
running. A worker that stopped instead would widen one database's fault to every worker in a
modular host without making the outcome any more certain. The cost is containment: while
completion stays broken, each attempt claims the eligible message due first, publishes it and
leaves it leased. Later attempts reach the messages behind it only while the earlier leases are
live; once a lease expires, that message is due first again and is published again. The worker
therefore cycles over the first-due messages it can claim within one lease duration, about one
per failure delay, and the messages behind them wait; when the failure delay is at least the
lease duration, every attempt republishes the first-due message and nothing behind it is
published. No failure budget is consumed, as with a supervisor restarting the host. A
failure to resolve an attempt's services or to dispose its scope is logged and retried in the same
way: startup has already resolved every service once, so a missing registration fails there. The
library sets no host-wide option.

### Dead letters and operator retry

A store-keyed `IOutboxDeadLetters<TStore>` lists and gets bounded metadata for one route, without
payload, tenant, correlation, tracing, exception text or lease tokens, and retries on the caller's
transaction. Retry applies only to an undispatched, dead-lettered, unleased row at the observed
revision; it makes the row eligible and resets only the since-retry count, keeping the envelope,
Attempts and lifetime evidence, and a stale request cannot reopen a later dead letter. Keyset pages
in dead-letter time and message-id order observe live state. Each continuation is bound to its store
kind, table, lane and failure-code filter through the shared `DeadLetterPageRequest`; each storage
package keeps its paging SQL. Reads see the caller's database visibility, never EF query filters.
The inbox has its own recovery contract ([0010](0010-durable-inbox.md)); there is no generic queue
protocol.

Consumers own classification, budgets, acceptance, admission, operator authority, credentials,
presentation and audit. Dispatch is privileged table-wide SQL with no per-message tenant binding,
and column grants do not enforce lifecycle transitions.

## Consequences

- Delivery is at least once under a stable MessageId; receivers deduplicate. An obsolete
  publisher's delivery can still be accepted after a successor's dead letter or retry; only its
  database writes are fenced. Counts cap committed observations, not executions. After a lost
  commit response, inspect fresh storage.
- Retrying an unrepaired row fails rebuild again; a route the operator store cannot select needs
  native repair. Unreadable rows add no storage state or authority.
- Consumers apply the DDL and grants before deploying, and every dispatcher and operator of one
  outbox runs the same Gloaming release; before 1.0 there is no retained-data compatibility
  ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).
- SQLite serializes every claim and write, so one dispatcher per database is supported; SQL Server
  needs the claim's index order. See the
  [SQLite limits](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits) and
  [SQL Server tables](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#tables).
- Payload editing, completed-message replay, lease renewal, FIFO, parallel dispatch and exactly-once
  effects are outside the decision; completed-row
  [retention](../../src/Gloaming.Messaging/docs/outbox-retention.md) is separate maintenance.

The [outbox](../../src/Gloaming.Messaging/docs/outbox.md) and
[outbox recovery](../../src/Gloaming.Messaging/docs/outbox-recovery.md) guides define setup, counts,
grants and supervision.
