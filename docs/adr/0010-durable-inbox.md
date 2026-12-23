# 0010: Durable inbox

Date: 2026-10-08. Status: Implemented.

## Context

A receiving module must retain a delivery before acknowledging its transport, recognise a
redelivery, and later apply local effects, completion and outgoing work together, without a
universal transaction or metadata runtime. A failure write in a transaction after processing can
protect a successor's completion, but cannot safely own counters and dead-letter state beside newer
failures or an operator's redrive; and a revision read inside an attempt that fully rolls back is no
durable attempt identity, since competing failed attempts observe the same one. Deleting processed
receipts ends duplicate evidence, so key and revision can recur for new work and an old operator
request would match it. Privileged SQL can retain values that current envelope admission rejects;
that deterministic failure must not retry forever, while provider, storage and commit failures are
no evidence against the envelope.

## Decision

### Ownership and intake before acknowledgement

Each receiving module owns its store key, its inbox table (from its storage package's DDL, in its
own migrations) and, for the hosting worker, explicitly keyed handler registrations. Intake, processing
and hosting are
selected independently; an inbox-only consumer needs no outbox, publisher, event sourcing, tenancy
or actor package. The packages and their transaction rules are the
[Messaging storage seam](0050-messaging-storage-seam.md).

Intake retains the complete admitted envelope on the caller's transaction (ReadCommitted where the
database has isolation levels); only committed intake permits transport acknowledgement or HTTP
acceptance. The key is subscription, producer and MessageId. A redelivery is compared with the
retained row, whether pending, dead-lettered or processed: equal name, schema version, payload,
tenant, correlation and causation return `AlreadyReceived`; anything else throws
`InboxMessageConflictException`, never an accepted duplicate. Trace context is not compared.
Payloads compare as JSON values on every database.
Producer and tenant metadata grant no access; trusted transport mapping, admission and decoding are
consumer policy. MessageId identifies a delivery, correlation groups related work and causation
names the immediate cause; delivery deduplication and logical business-action identity
([0023](0023-logical-command-receipts.md)) have different lifetimes.

### Processing in the caller's transaction

A processing step runs in the caller's transaction with the handler the caller passes; the caller
begins the transaction (an EF caller through a fresh context and scope per attempt) and commits
it, or rolls back when the step throws. The step's result is provisional until that commit: after
a rollback neither the processed mark nor a recorded failure persists. The step locks one eligible
delivery of the subscription and holds it through bounded handler work, completion and the
caller's commit. On PostgreSQL and SQL Server that is a row lock, and other processors skip the
held delivery. On SQLite it is the database write lock: every other writer, a competing step
included, waits until the caller's transaction ends, up to its connection's default
timeout, then fails with `SQLITE_BUSY`. A default transaction already waits at `BEGIN`.
A deferred caller that read before another connection committed cannot upgrade its read: it fails
with `SQLITE_BUSY_SNAPSHOT` once the same timeout has passed, since waiting cannot help
([0050](0050-messaging-storage-seam.md#sqlite-limits)). Local effects and optional outgoing work
share the transaction; external effects belong in the outbox. The handler receives the delivery
and the transaction, so an EF handler uses the context that began it without adopting a
transaction. Native locks release on connection loss, so the inbox needs no lease, renewal or
stale-token result; the outbox keeps its lease because acceptance happens outside its
transaction ([0009](0009-transactional-outbox.md)).

### Failure accounting

The step takes the delivery lock before a savepoint. A handler or completion failure rolls local
SQL back to it, earlier saves and outgoing SQL included; the lock survives, and the transaction
then holds only confirmed failure accounting and the consumer's decision for the caller to commit.
There is no later accounting transaction or public claim protocol. The savepoint undoes SQL, not
tracked state: the caller must discard the failed scope and its tracked proposals rather than
save them again, which the Hosting worker does by using a fresh scope per attempt. The store's
`IInboxFailurePolicy<TStore>` chooses a nonnegative delayed retry or a dead letter; without one,
retry continues at `RetryDelay` with `processing-failed`.

A delivery that cannot be rebuilt through current [admission](0034-durable-json-admission.md)
cannot populate an `InboxFailure`, and no local work has run: it is dead-lettered with
`materialization-failed` under the same lock, without savepoint, handler or policy, and logged by
MessageId only, since the same values fail on every selection. A provider read failure records
nothing.

A recorded failure is a result: the step returns `FailureRecorded`, which the caller's commit
makes durable, and logs it once. An exception means no outcome is known. Rollback, policy or
accounting failure throws
`InboxFailureAccountingException` with the delivery identity, the original error as its inner
exception and the accounting error, as does a handler that commits or rolls back the transaction
and so ends the savepoint.
Cancellation of the handler or its save, transaction loss and process death can leave no recorded
failure. Once the handler's outcome is known, savepoint rollback, accounting and completion ignore
the caller's token, and so does the EF adapter's commit of the step: cancelling them would only make
a known outcome uncertain. A lost commit response is ambiguous; nothing writes a compensation.

The optional sequential worker runs each step in a fresh scope, in a transaction it begins from
the consumer's `IInboxTransactionSource<TStore>`, commits once and disposes, with cooperative
cancellation, and polls again at once after `FailureRecorded`. On
`InboxFailureAccountingException` it logs a critical diagnostic with the delivery's identity; on
any other exception from the attempt, including a rejected or unanswered commit, an error. Either
way it disposes the transaction, which rolls back whatever did not commit (an unanswered commit
may have), waits its failure delay and polls again in a fresh scope. A lost connection during an
attempt therefore heals once the server has rolled back, and the host's other workers keep
running. A failure to resolve an attempt's services or to dispose its scope is logged and retried
in the same way; startup resolves them once, so a missing registration fails there. The library
sets no host-wide option.

### Dead letters and receipt generations

A dead letter is the retained row in a stopped state; `DeadLetteredAt` maps to `dead_lettered_at`,
as in the outbox. The store's `IInboxDeadLetters<TStore>` lists and gets bounded metadata for one
subscription and producer, paged as outbox dead letters are, and retries on the caller's
transaction. Each intake generation gets an immutable UUID `ReceiptId`, separate from MessageId and
the delivery key. Retry requires the observed `ReceiptId` and revision and applies only to an
unprocessed dead letter; it keeps the envelope and the generation's failure count, resets the
since-retry count and records the redrive. Revision advances on failure, completion and redrive, so
a stale request cannot reopen a later dead letter, nor an old generation match a new receipt under
the same key. UUIDs need no tombstone store or sequence shared by every transition. There is no
revision-only retry.

Processed receipts stay until a separately authorized batch deletes them, which ends duplicate and
content evidence: an old delivery can then queue and execute again under a new `ReceiptId`.
Unprocessed and dead-lettered rows are kept. Retention duration and scheduling are consumer choices.

Consumers own failure classification, codes and budgets, producer and tenant admission, operator
authentication and authorization, presentation and audit; there is no Access, Tenancy or
ActorIdentity dependency and no generic management framework. Constraints or version predicates
protect different deliveries touching the same aggregate. The handler contract is for trusted
code, not a sandbox against manual commits.
Transport lifecycle, acknowledgement, setup, scaling and cross-module coordination are consumer
composition; the optional RabbitMQ session is [0021](0021-optional-rabbitmq-session-lifecycle.md).

## Consequences

- Counts are committed failure observations, not executions or crashes; a budget caps recorded
  failures across replicas and restarts.
- A worker whose accounting path stays broken, or whose commit keeps being rejected, retries the
  same delivery every failure delay, running its handler each time (unless its envelope is
  unreadable) without consuming the failure budget, until the dependency is repaired; deliveries
  behind it on that worker wait. A commit whose response was lost may have committed the recorded
  failure:
  if it did, it counts against the budget and its retry delay holds the delivery back.
  Retrying an unrepaired row fails rebuild again.
- Consumers apply the DDL and grants before deploying, and every processor, operator and cleaner
  of one inbox runs the same Gloaming release; before 1.0 there is no retained-data compatibility
  ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).
- On SQLite a running handler blocks every other writer. On SQL Server intakes of distinct
  identities can deadlock, and handler errors that end the transaction go uncharged. See the
  [SQLite limits](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits) and
  [SQL Server differences](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql).
- Payload editing, discard, permanent duplicate registries, batch or parallel workers, ordering and
  exactly-once external effects are outside the decision.

The [inbox](../../src/Gloaming.Messaging/docs/inbox.md),
[recovery](../../src/Gloaming.Messaging/docs/inbox-recovery.md) and
[retention](../../src/Gloaming.Messaging/docs/inbox-retention.md) contracts define setup, counts,
grants and proofs.
