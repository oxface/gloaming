# 0010: Durable inbox

Date: 2026-10-08. Status: Implemented.

## Context

A receiving module must store a delivery before it acknowledges the transport, recognize a redelivery, and
later commit its local effects, the completion and outgoing work together, without a universal transaction
or a metadata runtime.

A failure that is written in a later transaction can't safely own counters and dead letters beside newer
failures or an operator's redrive. A revision that is read inside an attempt that rolls back identifies
nothing, because competing failed attempts observe the same one. Deleting processed receipts ends the
evidence of duplicates, so key and revision can recur for new work, and an old operator request would match
it. A stored row can hold values that the envelope rejects; it fails every time and must not retry forever.

## Decision

### Ownership and intake before acknowledgement

Each receiving module owns its inbox table and its handlers. Intake, processing and hosting are selected
independently, and an inbox needs no outbox, publisher, event sourcing or tenancy package. The packages are
those of the [Messaging storage seam](0050-messaging-storage-seam.md).

Intake stores the complete envelope on the caller's transaction, and only its commit permits the
acknowledgement. The key is subscription, producer and message ID. A redelivery with the same content is
recognized, whatever became of the first, and the same key with other content is a conflict and never an
accepted duplicate. The [inbox guide](../../src/Gloaming.Messaging/docs/inbox.md#intake-before-acceptance)
says what is compared. Producer and tenant keys prove nothing, so mapping the transport to a trusted
producer is the consumer's policy. Whether two deliveries mean the same business action is a separate
question with a longer lifetime ([0023](0023-logical-command-receipts.md)).

### Processing in the caller's transaction

A step locks up to its batch size of deliveries and holds the locks through all handlers, the completions and
the caller's commit. It calls the handler for one delivery after another. The handler gets the caller's
transaction, so an EF handler uses the context that began it. The step's result is provisional until that
commit. Effects outside the database belong in the outbox.

**The deliveries of a step share one transaction, and each has a savepoint of its own.** One lock statement
and one commit serve them all, and a failure takes back only the writes for its own delivery. When the
transaction is lost, nothing of the step is kept, and all of its deliveries are pending again.

**The inbox needs no lease.** The database releases the locks when the connection is lost, so there is nothing
to renew and no stale token. The outbox has a lease because its publication happens outside its transaction
([0009](0009-transactional-outbox.md)).

### Failure accounting

**A failure is recorded in the transaction that failed.** The step takes its locks before it sets the first
savepoint. When the handler fails, its SQL is rolled back to the delivery's savepoint, the lock stays, and the
failure is recorded under it. No second accounting transaction or public claim protocol is needed. The
savepoint undoes SQL and not tracked objects, so the base class for EF handlers clears its context's change
tracker before each further delivery, and the caller discards the scope after the step.

The consumer's policy decides between a retry after a delay and a dead letter; without one a failed delivery
is retried without end. A row that no longer forms an envelope is dead-lettered at once, without handler or
policy, because the same stored values fail on every selection.

**A recorded failure is a result, and an exception means that no outcome is known.** Once the handler's
outcome is known, the rollback, the accounting, the completion and the commit of the hosted worker ignore
the caller's token, because a cancellation would only make a known outcome uncertain. Nothing compensates a
commit whose response was lost.

**The hosted worker goes on after every exception**, in a fresh scope, for the
[same reason as the outbox worker](0009-transactional-outbox.md#failure-accounting-and-results). A lost
connection therefore heals by itself.

### Dead letters and receipt generations

A dead letter stays in the inbox table in a stopped state, so intake still recognizes a repeat. Operators
list and redrive dead letters of one subscription and producer on the caller's transaction.

**Each intake gets a new `ReceiptId`**, separate from the message ID. A redrive requires the observed
`ReceiptId` and revision: the revision keeps a stale request from a later dead letter, and the `ReceiptId`
from a new receipt under the same key. A redrive by revision alone was rejected for that reason. A UUID
needs no table of deleted keys and no sequence that every transition shares.

Processed receipts stay until the consumer's retention deletes them. That ends the evidence of duplicates:
an old delivery can then be stored and processed again. Unprocessed and dead-lettered rows are kept.

Consumers own the classification of failures, the budgets, the admission of producers and tenants, the
authority of operators and the audit. There is no dependency on Access, Tenancy or ActorIdentity and no
management framework. Transport and acknowledgement are the consumer's too; the RabbitMQ session is optional
([0021](0021-optional-rabbitmq-session-lifecycle.md)).

## Consequences

- A limit on failures caps recorded failures and not executions.
- While the accounting or the commit stays broken, a worker runs the same handler again after every failure
  delay, without using up the budget, and the deliveries behind it on that worker
  [wait](../../src/Gloaming.Messaging/docs/inbox-recovery.md#supervision-when-accounting-is-unconfirmed).
- The locks cover the step's own deliveries. Two deliveries that change the same business row still need a
  constraint or a version check of the consumer.
- A handler is trusted code. One that ends the transaction can commit its work without the completion.
- On SQLite a running handler [blocks every other
  writer](../../src/Gloaming.Messaging/Gloaming.Messaging.Sqlite/README.md#limits). On SQL Server the intakes
  of distinct messages can deadlock, and an error that ends the transaction isn't recorded as a failure
  ([differences](../../src/Gloaming.Messaging/Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql)).
- Every processor, operator and retention job of one inbox runs the same Gloaming release, and a release
  before 1.0 promises nothing about stored rows ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).
- Editing or discarding a delivery, a permanent registry of duplicates, parallel processing in one worker,
  an order and exactly-once external effects are outside the decision.

The [recovery](../../src/Gloaming.Messaging/docs/inbox-recovery.md) and
[retention](../../src/Gloaming.Messaging/docs/inbox-retention.md) guides have the policy, the counts, the
exceptions, the redrive and the grants.
