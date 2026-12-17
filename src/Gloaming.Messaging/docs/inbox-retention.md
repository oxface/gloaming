# Processed-inbox retention and deduplication expiry

Delete one finite batch through the
[PostgreSQL storage package](../Gloaming.Messaging.Postgres/README.md), independently of
intake, processing and dead-letter registration, on a transaction the caller begins and commits:

```csharp
await using var connection = await maintenanceDataSource.OpenConnectionAsync(cancellationToken);
await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
int deleted = await PostgresInboxRetention.DeleteProcessedBatchAsync(
    transaction, RenderDbContext.Inbox, "rendering.jobs", "exports", processedBefore,
    batchSize: 100, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Authorize the exact subscription/producer lane and maintenance credentials in consumer code.
The explicit DateTimeOffset cutoff normalizes to UTC and must not be later than the database
clock checked at operation start. Batch size is 1–1000. No retention duration or scheduler
is supplied. Keep maintenance separate from intake, processing and operator retry authority.

## Eligible states and concurrency

Only receipts with `processed_at < processedBefore AND dead_lettered_at IS NULL` qualify.
Processed means the local handler returned normally and its transaction completed, including
a handled business refusal. It does not mean a positive business outcome. Pending, delayed,
actively processed, dead-lettered and retried-but-unprocessed work is preserved regardless
of receipt age.

The operation runs in the caller's open ReadCommitted transaction, without an ambient
transaction, and rejects any other with `InvalidOperationException`. A materialized selection
chooses at most the batch size, ordered by processed time and PostgreSQL UUID order, in the
exact lane. Final DELETE matches the full delivery key and ReceiptId and rechecks
lifecycle/cutoff.
There is no processing lease predicate: inbox processing retains its native row lock and
transaction through local work and completion.

Selection takes no row locks; DELETE acquires native locks, which the caller's transaction holds
until it ends, so keep it short and dedicated. No UPDATE grant is required.
Competing cleaners can wait on the same candidates and delete fewer rows or zero after another
commits. A fixed candidate batch does not refill. Zero is not a global exhaustion guarantee.
Native errors, lock waits, deadlocks, command timeouts and cancellation propagate. Consumers
choose deadlines and whole-call repetition. Batch size does not bound scan cost, wait time,
WAL, vacuum work or disk reclamation; no throughput or online-maintenance guarantee is supplied.

The returned count is the rows deleted in the caller's transaction; deletion takes effect when
the caller commits. A lost commit response can leave deletion committed. Repeating the call may
delete another batch; there is no batch identity, compensating write or durable cumulative
deletion counter. After uncertainty, inspect
fresh state and decide repetition/reporting in consumer code. Cleanup never removes local business
effects, outgoing work or another lane's receipts.

## What expiry means

**An old delivery can queue and its handler can execute again after its processed receipt is
deleted.** Passing the cutoff alone does not expire it. While evidence remains, equivalent
intake returns AlreadyReceived and incompatible content conflicts, including completed or
dead-lettered receipts. Actual deletion removes that envelope comparison, failure/redrive
history and identity constraint. There is no permanent tombstone registry.

An admitted arrival after deletion can insert the same delivery key with a new ReceiptId,
database receipt time and zero receipt-local counters. Changed content under that key can
also be admitted once the original evidence is gone. Current producer/tenant admission,
decoding and business rules still apply. Sender IDs must remain stable on redelivery; new IDs
do not extend receiver deduplication. A receipt lifetime is not a global execution budget.

Choose the evidence window for the consumer's broker redelivery, outages, stale publishers,
operator retry and schema compatibility obligations. Sender completion/cleanup and transport
acknowledgement do not establish a universal safe horizon. Keep required v1 schema support
for old deliveries even after cleaning current receipts.

For longer-lived protection against duplicate business effects, retain consumer semantic
operation IDs, unique business keys or outcomes independently of inbox receipt cleanup.
Rendering's RenderJob key keeps one local job after receipt expiry; the independent PostgreSQL
proof deliberately uses a non-idempotent local counter and observes a second effect. Do not
mistake the sample's business constraint for permanent inbox delivery suppression.

Intake handles a receipt disappearing between INSERT ON CONFLICT and envelope comparison by
repeating insert/compare inside the same caller-owned ReadCommitted transaction. A retained
incompatible envelope still conflicts. After **three** insert/compare observations that cannot
observe a conflicting receipt, `System.Data.DBConcurrencyException` propagates without acceptance;
an RLS-hidden key or continuing removal must not create an unlimited loop. A duplicate result
observes retained evidence at the comparison statement snapshot; it does not pin that receipt
until transport acknowledgement. Cancellation, native errors and caller commit ownership remain.

## Operator authority across receipt generations

ReceiptId is an immutable, nonempty, database-generated UUID per retained receipt generation.
It does not change the delivery primary key or wire MessageId and grants no authority.
Duplicate intake and operator retry keep it. A new intake after deletion gets another value.
Revision and failure/redrive counts describe transitions within that generation.

The existing dead-letter metadata includes ReceiptId; retry requires both observed tokens:

```csharp
var item = await deadLetters.GetAsync(
    transaction.GetDbTransaction(), subscription, producer, messageId, cancellationToken);
if (item is not null)
    await deadLetters.RetryAsync(transaction.GetDbTransaction(), subscription, producer,
        messageId, item.ReceiptId, item.Revision, cancellationToken);
```

An old generation cannot retry a later receipt even when their revision values match.
Empty receipt tokens reject; there is no revision-only overload. After response loss reuse
the original ReceiptId/revision pair. Getting new tokens requires a new consumer policy decision.
List/Get/Retry registration, current authentication/authorization and the retained envelope
semantics remain in the [recovery contract](inbox-recovery.md).

## Native authority and schema

Native grants/RLS apply; EF query filters do not. Minimum privileges: schema USAGE, table
DELETE and SELECT on subscription_key, producer_key, message_id, receipt_id, processed_at and
dead_lettered_at. No payload, business-table, INSERT or UPDATE privilege is required. Intake,
processor and operator credentials gain no DELETE authority.

A DELETE grant is table-wide and cannot enforce lifecycle predicates against arbitrary SQL.
Use trusted application admission and, where required, consumer-owned native SELECT/DELETE
policies restricting tenant/lane and processed state. The independent PostgreSQL proof forces
RLS, uses metadata-only credentials and demonstrates that an unrelated EF filter is not the
maintenance authority. The library installs no policies, roles, bypass or grant reconciler.

Retention relies on the nonnull `receipt_id` with a `gen_random_uuid()` default and a nonempty
constraint, which the package's [inbox DDL](../Gloaming.Messaging.Postgres/README.md#tables)
creates, as the Rendering, Inventory and Sales migrations do. The DDL also creates a partial
`(subscription_key, producer_key, processed_at, message_id)` index on processed, not
dead-lettered rows, which serves the batch's lane, cutoff and order; every processed receipt
writes it. Migrations take native locks; no online rollout is certified.

Column-restricted inspection/retry roles need explicit receipt_id SELECT; full inbox SELECT
grants cover it. Generation defaults require no sequence privilege. Intake, operator retry and
cleanup of one inbox run the same Gloaming release; mixed releases are unsupported, and before
1.0 a release need not read rows that an earlier release stored
([pre-1.0 versions](../../../docs/compatibility.md#pre-10-versions)). Stopping cleanup
does not restore deleted evidence. Fleet rollout remains consumer policy. Consumer-native
migrations remain explicit; no worker migrates on startup.

## Executable adoption

The library supplies the batch operation, not a command. A consumer invokes it from its own
finite command or scheduled job with a separately credentialed maintenance connection and an
explicit UTC cutoff and batch size; no additional permanent worker is required. Any check of
that login's effective privileges is consumer policy: the library checks no grants.

Dead letters remain for repair and authorized retry. Discard/purge, permanent duplicate
registries, supplied scheduling, durable cumulative cleanup accounting and operator consoles
are not implemented. These supported limits grant neither permanent delivery suppression nor
terminal-deletion support. [Completed-outbox cleanup](outbox-retention.md) has a different
sender-history contract.
