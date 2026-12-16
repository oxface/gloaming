# PostgreSQL transactional messaging

References the Messaging EF layer and native Npgsql EF. No RabbitMQ/Rebus transport or
business contract dependency. PostgreSQL is explicit: incompatible provider/model setup
fails when resolving the producer/dispatcher, before publication.

Optional [finite due-time intents](../docs/due-intents.md) use the same package and owning
outbox. Explicit Stage/Suppress/Release operations retain occurrences and perform bounded
atomic handoff; source policy, clock, native transaction/save/commit and worker composition
remain consumer-owned. Select ConfigurePostgresDueIntents and its save validation separately.
The occurrence record accepts no EF query filters; restrict its rows with PostgreSQL RLS.

Optional [technical contribution sets](../docs/contributions.md) retain named content and one
completion/timeout notice with consumer-selected participant/count policy. Select their own
mapping/save guards; no workflow runner, recurrence package or business approval model is required.

```csharp
// In the module's native OnModelCreating:
model.ConfigurePostgresOutbox("inventory", "outbox_messages");

// Native context registration remains consumer-owned.
services.AddPostgresOutbox<InventoryDbContext>();
services.AddPostgresOutboxDispatcher<InventoryDbContext, InventoryPublisher>(
    new OutboxDispatchOptions(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));
```

Producer and dispatcher registrations are independent and scoped. `AddPostgresOutbox` binds
`IOutbox<TDbContext>` to `PostgresOutbox<TDbContext>`; a caller can also construct
`new PostgresOutbox<TDbContext>(context)` without registering anything. The context supplies the
mapped table name and command timeout, so the transaction need not be the context's. The
publisher/options are bound to the specified context, not a global IMessagePublisher; a second
dispatcher registration for the same context throws. Each context owns one
outbox table; modules can use separate schemas/table names. Existing tenant ownership/filter
utilities can protect TenantKey explicitly; tenantless rows are also supported.

Producer journey:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Decide/change business state using native concurrency predicates.
await outbox.EnqueueAsync(transaction.GetDbTransaction(), message, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Enqueue inserts the row at once with SQL on the caller's open transaction, without an ambient
transaction, and preserves the caller's isolation level. No change tracker, registry or save
guard is involved. The row is written before the business save: commit only when every write in
the transaction succeeded, or the message commits without the business change.

Dispatch takes an open connection with no transaction on it, for example from
`OpenDispatchConnectionAsync` on an independent context, and never opens, closes or disposes it.
It begins short ReadCommitted claim and completion/retry transactions on that connection with
ADO.NET, so EF transaction interceptors, including a row-security lane's per-transaction check,
don't run for them; connection interceptors run when the context opens the connection.
FOR UPDATE SKIP LOCKED skips locked candidates; a fresh lease token, database-clock expiry
and attempt increment are committed before publication. Completion or retry requires the
same token, undispatched status and an unexpired lease. Stale publishers cannot complete or
defer a successor's claim. No database transaction/row lock is held during network work.

Publisher failure records lease-fenced failure observations and selects the consumer's delayed
retry or dead-letter decision, then returns `FailureRecorded`. Without a policy, the configured
retry delay remains indefinite. Unconfirmed failure accounting and unconfirmed completion after
normal publication return throw typed faults that stop the optional worker; see
[accounting and completion faults](../docs/outbox-recovery.md#accounting-and-completion-faults-supervision).
Publication cancellation or abandonment can leave retained claims for expiry; transport
acceptance remains uncertain.
RetryDelay may be zero; LeaseDuration must be positive. No hidden producer or transport retry.
A zero RetryDelay, or a policy's `RetryAfter` with a zero delay, makes a failed message
claimable again at once. The optional worker polls again at once after `FailureRecorded`, so a
message that keeps failing with a zero delay is retried without pause, with one Error entry per
attempt. Where the worker runs, use a positive delay or a policy that dead-letters after a
bounded number of attempts.

The dispatcher bounds publication by the lease: it cancels the token it passes to the publisher
after three quarters of `LeaseDuration`, measured from before the claim, and records that
publication as a failure whose exception is a `TimeoutException`. The failure policy then
decides, `available_at` moves and later rows on the route are claimed. The last quarter keeps
the record inside the lease that fences it. A publisher that ignores its token keeps running;
if it outlasts the lease, its result is `ClaimLost` and a successor may publish again.

Size the lease from the publisher's own deadline. Give the transport client a deadline well
below three quarters of `LeaseDuration`, so that a slow transport fails with its own error
before the dispatcher's deadline, and completion or accounting still fits inside the lease. The
[Delivery sample](../samples/Delivery/README.md#guarantees-and-limits) pairs a 30-second lease
with a five-second publication deadline.

The schema has a stable GUID primary key, JSONB payload, optional tenant key, database-generated
queued/available timestamps, dispatched timestamp, lease token/expiry and long attempts.
Consumer migrations create/update it, including recovery counts, revision, safe failure metadata
and dead-letter/redrive times. Attempts counts committed claims. The candidate index excludes dispatched/dead-lettered records;
finite completed retention is separately callable below. Keep the
[provided table](#provided-tables); schema/table names and ownership/filter configuration are
customizable.
JSONB preserves JSON meaning, not original text formatting, property order or numeric spelling.
JsonElement is used for an owned opaque payload; no JSON query abstraction is provided.

Dispatch deliberately executes privileged table-wide SQL across owners; query filters do
not authorize that operation. Restrict invocation and grant the host appropriate database
permissions. A publisher needing tenant business access establishes a different admitted
scope. This dispatcher does not impersonate each owner or infer trust from the payload.

At-least-once delivery requires continued dispatch, accepting transport and retained records.
Duplicate effects remain receiver-owned. There is no FIFO, global concurrency cap, lease
renewal, automatic pruning or exactly-once promise. Consumer-selected stop policy and separately registered
AddPostgresOutboxDeadLetters provide bounded List/Get and identity-preserving Retry. See
[outbox recovery, supervision and schema/grant obligations](../docs/outbox-recovery.md), the
[supported contract and limits](../docs/capabilities.md) and actual
[Inventory RabbitMQ publisher](../../../samples/Wholesale/IntegrationTests/Scenarios/EventPersistence/InventoryRabbitMqPublisher.cs).

`await database.ReadPostgresOutboxBacklogAsync(routeKey, cancellationToken)` reads aggregate
counts and oldest eligible age using one database statement time on a fresh independent context.
It registers no services and takes no claims/row locks. Native grants/RLS apply; EF filters do
not. A metadata-only SELECT role needs six lifecycle columns and schema USAGE, with no payload
SELECT or UPDATE; dispatch grants suffice. See [snapshot semantics and consumer health
checks](../docs/outbox-observability.md).

`await database.DeleteCompletedPostgresOutboxBatchAsync(routeKey, completedBefore, batchSize, token)`
is separately authorized maintenance on a fresh context. It deletes at most 1–1000 completed
rows strictly before an admitted, nonfuture database-clock cutoff. Native DELETE locking can
wait; a missing commit response may leave deletion committed. It requires DELETE plus six-column
metadata SELECT, with no UPDATE or payload read. Dispatcher grants remain unchanged. The mapped
retention index serves the batch. Consumers own retention windows, migration rollout and
repetition. See [retention, identity history
and maintenance authority](../docs/outbox-retention.md).

Inbox-only consumers configure/register the inbox independently and need no outbox table or
publisher. Intake requires the caller's open ReadCommitted transaction without an ambient
transaction; the caller commits. A retained key combines
subscription, producer and message ID; incompatible envelope redelivery throws rather than
silently deduplicates. A separate comparison statement observes a concurrent winning insert.
If retention removed the winner, intake tries insertion again. Three unobservable conflicting-key
observations throw DbUpdateConcurrencyException; native SELECT/RLS visibility remains required.
Payload equality uses PostgreSQL JSONB values, including numeric equality, not a lexical hash.

Processing runs one step in the caller's open ReadCommitted transaction, without an ambient
transaction; the caller commits it when a result returns and rolls it back when the step
throws. FOR UPDATE SKIP LOCKED holds the delivery through bounded local handler work, completion
and the caller's commit. No inbox lease expires while that transaction is open.
On a handler or completion failure, savepoint rollback undoes local effects while retaining
the original delivery lock. Native SQL records only failure accounting and consumer-selected
retry/dead-letter state, which the caller's commit makes durable. Without a keyed policy, the
nonnegative RetryDelay remains the default.
A retained envelope that was read but cannot be rebuilt never reaches a handler: it is
dead-lettered with `materialization-failed` under the same lock, with no savepoint and no policy,
and logged by message ID only. A provider read failure is not charged to the delivery.
No later transaction writes obsolete retry metadata after releasing the lock. Separately registered AddPostgresInboxDeadLetters
provides typed metadata list/detail and re-enables a
dead-lettered row at the observed ReceiptId and revision. ReceiptId distinguishes receipt
generations after deletion; the delivery key and wire MessageId remain unchanged. Consumer authority, migrations and restricted
grants remain explicit; see [recovery setup](../docs/inbox-recovery.md). Cancellation/connection
loss may leave no recorded failure; a commit response may be ambiguous.
DeadLetteredAt maps to `dead_lettered_at`, with a partial dead-letter lookup index. Reads use typed
EF projections, respect query filters/RLS and return no payload; cursors are scoped positions.
Every dead-letter operation runs on the caller's transaction, which the caller commits. List and
Get read through the context, so the transaction must be the one begun through that context.
Rollback/policy/accounting SQL failure throws
InboxFailureAccountingException with delivery identity and both original errors. Accounting
is unconfirmed, not necessarily uncommitted. The optional inbox worker faults on this exception;
native host supervision and consumer repair/restart policy govern what follows.

This protocol does not make another module/context or external side effect atomic. Native
business concurrency predicates remain necessary for different deliveries touching shared state.
See [full inbox setup/errors/limits](../docs/inbox.md).

`await database.DeleteProcessedPostgresInboxBatchAsync(subscriptionKey, producerKey, processedBefore, batchSize, token)`
owns one separately authorized, bounded ReadCommitted cleanup transaction on a fresh context.
Only processed, non-dead-lettered receipts strictly before a nonfuture cutoff qualify; batch
size is 1–1000. A mapped partial index on processed, non-dead-lettered receipts serves it.
DELETE plus six-column metadata SELECT suffices; no UPDATE or payload read is
required. Native grants/RLS apply. Missing commit responses remain ambiguous. Old delivery can
queue and execute again after evidence deletion. See [inbox retention, authority,
deduplication expiry and executable adoption](../docs/inbox-retention.md).

## Provided tables

Every table this package and the recurrence package provide keeps what its `Configure*` method
maps. Constructing an operation, or resolving a registered one, applies the
[provided-table mapping check](../Gloaming.Messaging.EntityFrameworkCore/README.md#provided-table-mapping-check)
to it, once per model and without opening a connection.

Tenant ownership and query filters are the deliberate difference. Inbox and outbox records
accept query filters: their native SQL operations ignore them, and their dead-letter reads
respect them. Tenant ownership of their `TenantKey`, which makes that column required and a
concurrency token, is the one accepted column change. Occurrence, contribution and recurrence
records reject query filters, and the contribution and recurrence operations also require
unfiltered occurrence records.

## Identifiers

`ConfigurePostgresDueIntents` and `ConfigurePostgresContributions` use their schema and table
names as quoted PostgreSQL identifiers. Each name must be nonblank, contain no NUL, `{` or `}`
character and have at most 63 UTF-8 bytes, because PostgreSQL truncates a longer identifier and
the operations' native SQL reads a brace as a format item. The mapping
rejects any other name with an `ArgumentException` for that parameter.

## Payload budget

Envelopes admit at most 1 MiB of canonical JSON: the UTF-8 length of the payload's PostgreSQL
JSONB text rendering, in which every number appears in full positional form. See
[payload admission](../Gloaming.Messaging/README.md#payload-admission). Contribution values
follow the same rule. Intake, enqueue, due-intent staging and contribution registration receive payloads admitted
before any SQL runs, so this provider writes only payloads within the budget. Inbox processing,
outbox dispatch, due-intent release and contribution additions and timeouts admit an envelope
again when they rebuild it from a row. That check rejects a row another writer stored beyond
the budget only after PostgreSQL has rendered it and the worker has read it in full, so it does
not bound the read.

## Observability

See [durable message observability](../docs/observability.md) for optional W3C context and its columns, native
activity/meter names, failure logs and host-owned exporter configuration.
