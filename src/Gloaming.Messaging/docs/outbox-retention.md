# Completed-outbox retention

Delete one finite batch explicitly, independently of dispatch or dead-letter registration, on
a transaction the caller begins and commits:

```csharp
await using var connection = await maintenanceDataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
int deleted = await PostgresOutboxRetention.DeleteCompletedBatchAsync(
    transaction, ExportDbContext.Outbox, "exports.render", completedBefore, batchSize: 100,
    cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The example uses the [PostgreSQL storage package](../Gloaming.Messaging.Postgres/README.md);
`SqlServerOutboxRetention` and `SqliteOutboxRetention` take the same arguments. Consumer code
authorizes the exact nonblank route, maintenance credential and evidence window. BatchSize is
admitted by [`MessagingStorageRules`](../Gloaming.Messaging/README.md#shared-storage-rules). CompletedBefore accepts a DateTimeOffset, normalizes it to UTC and rejects a cutoff later
than the database time checked at operation start. There is no default retention duration or
automatic scheduler.

## Selection and concurrent execution

The operation runs in the caller's open transaction, at the isolation level its storage package's
README requires, and rejects any other with `InvalidOperationException`. An EF caller can pass a
transaction it began through a context. After checking the cutoff against the database clock, it
deletes at most BatchSize rows in dispatched_at then message-ID order (each database's own UUID
ordering). It deletes only rows with the exact route, dispatched_at strictly before the cutoff,
no dead letter and no lease token/expiry. Pending, delayed, leased, dead-lettered, boundary-time
and other-route work are preserved.

DELETE acquires native locks, which the caller's transaction holds until it ends. This requires
no UPDATE privilege. Zero does not prove exhaustion. On PostgreSQL a materialized candidate
SELECT without row locks precedes a DELETE that rechecks the final predicates, so competing
cleaners can select the same rows, wait, and delete fewer or zero after another commits, and a
fixed candidate batch does not refill after concurrent changes. Each storage package states its
own statement and locking. Database lock waits, deadlocks, SQL faults, cancellation and command
timeouts retain native behavior; consumers configure deadlines and any whole-call retry. There
is no SKIP LOCKED, fairness or latency guarantee.

The returned count is the rows deleted in the caller's transaction; deletion takes effect when
the caller commits. Errors propagate without compensation
or hidden retries. A missing commit response can leave deletion committed. Repeating the same
route/cutoff may delete another batch; it is not an idempotent batch identity or a durable total.
Inspect fresh storage and decide repetition/reporting in consumer code. Cleanup never publishes
or updates inbox data, claims, failure counts or retry eligibility.

## Identity history and authority

Deleting removes the sender's envelope, identity constraint and failure/redrive evidence for
those rows. Keep message identities unique after cleanup; there is no permanent tombstone
registry. A producer can insert a previously deleted MessageId again. Completed state also
does not prove every obsolete publisher has stopped: a late publisher may still accept
externally after deletion, although its old token cannot complete/account or recreate a row.
Receiver deduplication and semantic idempotency remain necessary. Choose the evidence window
and inbox deduplication lifetime independently; cleanup is not completed-message replay.

Database grants and row security, where the database has them, govern visible/deletable rows;
EF query filters are not applied. On PostgreSQL the minimum privileges are schema USAGE, table
DELETE and SELECT on message_id, destination, dispatched_at, dead_lettered_at, lease_token and
lease_until; the proofs establish them only there. No payload SELECT, INSERT or UPDATE is
required. Dispatch credentials need no DELETE and cannot delete. Use separately admitted
maintenance authority instead of expanding dispatcher or HTTP operator permissions.

A DELETE grant is table-wide and cannot itself enforce the legal lifecycle predicate against
arbitrary SQL. Trusted application admission and any native row-security restriction remain
consumer obligations. RLS can restrict SELECT/DELETE to an admitted tenant and completed state;
owners must review effects on every producer/dispatcher role when enabling it. The library does
not install roles, change policies, bypass RLS or reconcile grants.

## Consumer adoption and schema

The library supplies the batch operation, not a command. A consumer invokes it from its own
finite command or scheduled job with a separately credentialed maintenance connection and an
explicit UTC cutoff and batch size. Any check of that login's effective privileges is
consumer policy: the library checks no grants.

The storage package's outbox DDL creates a partial `(destination, dispatched_at, message_id)`
index on dispatched rows, which serves the batch's route, cutoff and completion order. Every
dispatch completion therefore also writes this index. Exports' single migration creates it with
the outbox table. Apply consumer migrations explicitly before cleanup. The index lets a batch
stop at its row limit when the planner uses it, but on PostgreSQL dead entries left by earlier
batches still add scan cost until vacuum. Batch row limits do not bound lock time, log volume,
disk reclamation or vacuum behavior; this capability supplies no capacity benchmark, online
index rollout or automatic maintenance service.

[Dead-letter retry](outbox-recovery.md), [backlog snapshots](outbox-observability.md) and
[inbox expiry](inbox-retention.md) have separate contracts.
