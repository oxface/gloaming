# Processed-inbox retention and deduplication expiry

Delete one finite batch with the storage package's `DeleteProcessedBatchAsync` (here
[PostgreSQL's](../Gloaming.Messaging.Postgres/README.md); `SqlServerInboxRetention` and
`SqliteInboxRetention` take the same arguments), independently of intake, processing and
dead-letter registration, on a transaction the caller begins and commits:

```csharp
await using var connection = await maintenanceDataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
int deleted = await PostgresInboxRetention.DeleteProcessedBatchAsync(
    transaction, RenderDbContext.Inbox, "rendering.jobs", "exports", processedBefore,
    batchSize: 100, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Authorize the exact subscription/producer lane and maintenance credentials in consumer code.
The explicit DateTimeOffset cutoff normalizes to UTC. A cutoff in the future is not refused: it
deletes all the lane's processed receipts, batch by batch. Batch size is admitted by
[`MessagingStorageRules`](../Gloaming.Messaging/README.md#shared-storage-rules). No retention duration or scheduler
is supplied. Keep maintenance separate from intake, processing and operator redrive authority.
The library supplies the batch operation, not a command: a consumer invokes it from its own
finite command or scheduled job with a separately credentialed maintenance connection. Any
check of that login's effective privileges is consumer policy; the library checks no grants.

## Eligible states and concurrency

Only receipts with `processed_at < processedBefore AND dead_lettered_at IS NULL` qualify.
Processed means the local handler returned normally and its transaction completed, including
a handled business refusal. It does not mean a positive business outcome. Pending, delayed,
actively processed, dead-lettered and redriven-but-unprocessed work is preserved regardless
of receipt age.

The operation runs in the caller's open transaction, at the isolation level its storage package's
README requires, and rejects any other with `InvalidOperationException`. It deletes at most the
batch size of eligible receipts in the exact lane, in processed-time then message-ID order (each
database's own UUID ordering), and rechecks lifecycle and cutoff as it deletes. There is no
processing lease predicate: inbox processing holds its native lock and transaction through local
work and completion. On PostgreSQL a materialized selection without row locks precedes a DELETE
that matches the full delivery key and ReceiptId, so competing cleaners can wait on the same
candidates and delete fewer rows or zero after another commits, and a fixed candidate batch does
not refill. Each storage package states its own statement and locking.

DELETE acquires native locks, which the caller's transaction holds until it ends, so keep it
short and dedicated. No UPDATE grant is required. Zero is not a global exhaustion guarantee.
Native errors, lock waits, deadlocks, command timeouts and cancellation propagate. Consumers
choose deadlines and whole-call repetition. Batch size does not bound scan cost, wait time, log
volume, vacuum work or disk reclamation; no throughput or online-maintenance guarantee is
supplied.

The returned count is the rows deleted in the caller's transaction; deletion takes effect when
the caller commits. A lost commit response can leave deletion committed. Repeating the call may
delete another batch; there is no batch identity, compensating write or durable cumulative
deletion counter. After uncertainty, inspect fresh state and decide repetition/reporting in
consumer code. Cleanup never removes local business effects, outgoing work or another lane's
receipts.

## What expiry means

**An old delivery can queue and its handler can execute again after its processed receipt is
deleted.** Passing the cutoff alone does not expire it. While evidence remains, equivalent
intake returns AlreadyReceived and incompatible content conflicts, including completed or
dead-lettered receipts. Actual deletion removes that envelope comparison, failure/redrive
history and identity constraint. There is no permanent tombstone registry.

An admitted arrival after deletion can insert the same delivery key with a new
[ReceiptId](inbox.md#intake-before-acceptance), database receipt time and zero receipt-local
counters. Changed content under that key can also be admitted once the original evidence is
gone. Current producer/tenant admission, decoding and business rules still apply. Sender IDs
must remain stable on redelivery; new IDs do not extend receiver deduplication. A receipt
lifetime is not a global execution budget. An operator redrive observed before deletion cannot
target the new receipt ([receipt-generation
redrive](inbox-recovery.md#authorized-redrive-of-retained-work)). A receipt deleted between intake's
insert and its comparison is handled as [inbox intake](inbox.md#intake-before-acceptance) states.

Choose the evidence window for the consumer's broker redelivery, outages, stale publishers,
operator redrive and schema compatibility obligations. Sender completion/cleanup and transport
acknowledgement do not establish a universal safe horizon. Keep required v1 schema support
for old deliveries even after cleaning current receipts.

For longer-lived protection against duplicate business effects, retain consumer semantic
operation IDs, unique business keys or outcomes independently of inbox receipt cleanup.
Rendering's RenderJob key keeps one local job after receipt expiry; the independent PostgreSQL
proof deliberately uses a non-idempotent local counter and observes a second effect. Do not
mistake the sample's business constraint for permanent inbox delivery suppression.

## Authority and schema

Database grants and row security apply where the database has them; EF query filters do not.
On PostgreSQL the minimum privileges are schema USAGE, table DELETE and SELECT on
subscription_key, producer_key, message_id, receipt_id, processed_at and dead_lettered_at; the
proofs establish them only there. No payload, business-table, INSERT or UPDATE privilege is
required. Intake, processor and operator credentials gain no DELETE authority.

A DELETE grant is table-wide and cannot enforce lifecycle predicates against arbitrary SQL.
Use trusted application admission and, where required, consumer-owned native SELECT/DELETE
policies restricting tenant/lane and processed state. The independent PostgreSQL proof forces
RLS, uses metadata-only credentials and demonstrates that an unrelated EF filter is not the
maintenance authority. The library installs no policies, roles, bypass or grant reconciler.

The storage package's inbox DDL creates a partial
`(subscription_key, producer_key, processed_at, message_id)` index on processed, not
dead-lettered rows, which serves the batch's lane, cutoff and order; every processed receipt
writes it. Migrations take native locks; no online rollout is certified. Intake, operator redrive
and cleanup of one inbox run the same Gloaming release
([deployment](inbox-recovery.md#schema-and-grants)). Stopping cleanup does not restore deleted
evidence.

Dead letters remain for repair and authorized redrive.
[Completed-outbox cleanup](outbox-retention.md) has a different sender-history contract.
