# Inbox dead letters and operator retry

PostgreSQL inbox processing records confirmed failures durably, supports consumer-selected
dead-letter state, and provides separately registered retry of the unchanged retained delivery.
This extends [ordinary inbox processing](inbox.md). The comparable
[outbox store](outbox-recovery.md) retains its separate lease-fenced publication protocol.
A dead letter is the original retained row in a stopped state, not a second physical queue.

## Consumer classification and stop policy

```csharp
services.AddPostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, new InboxProcessingOptions(TimeSpan.FromSeconds(1)));
services.AddInboxFailurePolicy<RenderDbContext, RenderInboxFailurePolicy>("rendering.jobs");
```

Implement `IInboxFailurePolicy<TStore>.Decide(InboxFailure)`. Return either
`new InboxFailureDecision.RetryAfter(nonnegativeDelay, safeCode)` or
`new InboxFailureDecision.DeadLetter(safeCode)`. A zero delay makes the delivery eligible again at
once, as for the outbox. The optional worker polls again at once after `FailureRecorded`, so a
delivery that keeps failing with a zero delay is retried without pause, with one Error entry per
attempt. Where the worker runs, use a positive delay or a policy that dead-letters after a bounded
number of attempts. The [rendering policy](../samples/Delivery/Rendering/RenderInboxFailurePolicy.cs)
classifies PostgreSQL serialization/deadlock failures and command conflicts. Its three-failure
budget, delay and codes are consumer choices, not library defaults.

Registration is scoped and keyed by store/subscription; duplicates reject. The policy receives
the original exception, subscription, retained envelope and proposed counts including this failure.
Decide synchronously without I/O or business mutation. Use safe, nonblank codes of at most
128 UTF-16 code units, never exception text, credentials or payloads. Codes must also meet the
[PostgreSQL text requirements](../Gloaming.Messaging.Postgres/README.md#failure-codes).
Invalid/null decisions and policy exceptions abort accounting, preserving both errors in
InboxFailureAccountingException (derived from AggregateException).
These are trusted application-code obligations, not a sandbox against context misuse.

Omission retains indefinite retry **for handler and completion failures** by the existing
nonnegative InboxProcessingOptions.RetryDelay, with technical code `processing-failed`
(`MessagingFailureCodes.ProcessingFailed`). A failed save in an `EfInboxHandler` is a handler
failure.

A provider read error is not evidence of a bad envelope and does not enter failure accounting.
If the retained values were read but cannot be materialized as an IncomingMessage, the processor
dead-letters the row with `materialization-failed` (`MessagingFailureCodes.MaterializationFailed`)
under the original delivery lock, as the outbox does. No failure policy is consulted: the same
retained values would fail again on every selection. The handler is never called for this row.
After recording the dead letter the processor returns `FailureRecorded`, which the caller's
commit makes durable. Later deliveries remain
eligible. Repair the row, then use operator retry; a redrive without repair repeats the same
materialization and accounting.

## What commits after a failure

The processor acquires its delivery row lock **before** establishing a native savepoint.
Handler/completion failure rolls local work back to that savepoint, including earlier
executed saves and outgoing SQL. The original delivery lock remains held. Parameterized native
SQL records only the failure decision/metadata in the surviving transaction, which the caller
then commits. Failed tracked proposals are never saved again; dispose the entire scope.

FailureCount is committed failure observations within the retained receipt generation. FailuresSinceRedrive counts them since
the latest applied retry. Both increment once with Revision, LastFailedAt and LastFailureCode.
Retry sets database-clock AvailableAt; dead-letter state sets DeadLetteredAt and excludes selection.
Success retains failure/redrive evidence and increments revision with completion. All recorded
times come from PostgreSQL.

A recorded failure is an outcome, so the processor returns `FailureRecorded` and logs it
once: with the original handler or completion exception, or, for an envelope that cannot be
rebuilt, with the message ID only, because validation messages can describe retained values.
The caller's commit makes it durable.
Dead-letter state is not Processed. An exception from
`ProcessNextAsync` means no outcome is known; the caller rolls back. The optional worker treats
`FailureRecorded` as found work: it polls again at once in a fresh scope, without another log
entry or its `FailureDelay`; the recorded retry delay already holds back the failed delivery,
unless it is zero.
Other processors skip the locked delivery and process unrelated work, including
while rollback/accounting is in progress.

Rollback, policy or metadata SQL failure throws
InboxFailureAccountingException. Its SubscriptionKey/ProducerKey/MessageId identify the retained
delivery; ProcessingFailure and AccountingFailure preserve the original errors, also retained
in that order by InnerExceptions. Accounting was not confirmed; roll the transaction back, as
disposal does. A failure of the caller's commit is an ordinary exception, not this one: a lost
commit response may still leave the outcome committed. No later transaction
writes retry metadata after releasing the lock, so an obsolete attempt cannot overwrite a successor.

Cancellation of the handler or its save, connection loss and process death do not guarantee a
recorded failure. Once the handler has returned or thrown, savepoint rollback, accounting and
completion run with `CancellationToken.None`, and the EF adapter's transaction body commits with
it too; requested cancellation waits for
these bounded writes instead of turning a known outcome into an uncertain one. A transaction
that cannot recover its savepoint is disposed without another accounting write. Counts describe
committed observations, not all handler entries/crashes. A cap limits recorded failures across
replicas/restarts, not every execution. Noncooperative handlers can still hold locks/delay shutdown.
Once a commit is attempted, a missing response is ambiguous. Never infer rollback or issue a
compensating failure write; fresh storage determines completion/dead-letter state/eligibility.

## Supervision when accounting is unconfirmed

The optional AddInboxWorker stops polling, logs a distinct critical diagnostic, and faults
its BackgroundService execution task if the step throws InboxFailureAccountingException or the
transaction delegate throws after the step returns `FailureRecorded`. The latter includes a
rejected commit and a lost commit response. The worker surfaces the original exception and does
not apply FailureDelay or start another handler attempt for either fault. Repeated handler execution cannot
repair a persistently broken accounting path or reliably consume its durable failure budget.
Requested worker shutdown during accounting waits for the accounting to finish, then ends the
worker without another poll.

Native .NET HostOptions.BackgroundServiceExceptionBehavior governs the host's response.
StopHost, the native default, begins shutdown of the whole host, including its other services.
Ignore leaves the host running with this worker faulted; it does not restart the worker.
Direct processor callers own equivalent supervision. Alerting, readiness, deployment restart
policy and process exit status remain consumer responsibilities. The library installs no
host-wide supervision setting.

Repair the accounting dependency, then restart the worker/host and inspect fresh storage.
An unrecorded failure leaves the last committed row state; a missing commit response can
instead leave committed retry/dead-letter state. The existing authorized operator retry applies only
to an actually dead-lettered row at its observed ReceiptId and revision. It is not a command to restart a
faulted worker. Stopping contains repeated selection but pauses all messages on that worker
until it is restarted; it does not promise progress while accounting remains broken.

Supervision adds no lease, durable started-at marker or global execution budget.
Process death and other unrecorded attempts retain the failure-accounting limits above.

## Authorized retry of retained work

```csharp
services.AddPostgresInboxDeadLetters<RenderDbContext>(RenderDbContext.Inbox);

// Authenticate/authorize first; select permitted subscription/producer in consumer code.
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var page = await deadLetters.ListAsync(transaction.GetDbTransaction(),
    "rendering.jobs", "exports", new(PageSize: 25), cancellationToken);
var item = await deadLetters.GetAsync(transaction.GetDbTransaction(),
    "rendering.jobs", "exports", messageId, cancellationToken);
if (item is not null)
    await deadLetters.RetryAsync(transaction.GetDbTransaction(), "rendering.jobs", "exports",
        messageId, item.ReceiptId, item.Revision, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

IInboxDeadLetters runs each operation as SQL on the caller's open transaction, without an
ambient transaction, and the caller commits. Any transaction on the inbox's database works: a
Dapper caller passes its own, and an EF caller passes the one it began through its context. The
registered store is scoped and needs no handler, worker or publisher.
Resolving it grants no authority; consumer authorization, database grants and RLS govern the row.

ListAsync returns a detached InboxDeadLetterPage with at most 100 items (default 50) and
an optional NextCursor. The required subscription/producer select one exact lane; an optional
FailureCode matches exactly. Blank codes, codes longer than 128 UTF-16 code units, and page sizes
outside 1–100 reject. Supply a code that meets the PostgreSQL text requirements above.
Pass NextCursor as InboxDeadLetterQuery.After for the next page; page size may change.
Cursors bind the inbox schema/table, lane and filter, and malformed/unsupported/mismatched
tokens reject before database work. They are positions, not authorization credentials or a
multi-page snapshot. That binding covers the table's schema and name and the explicit
subscription, producer and failure-code inputs; consumers preserve the same authorization and
RLS context across pages.

Ordering is database dead-letter time then database UUID order. In an unchanged result set,
tied timestamps page without skipping or repeating stable rows. Retried rows disappear, and
a delivery dead-lettered again can move forward and appear again. An empty continuation page
is possible after concurrent retries. There is no total count or retained change feed. After a processed receipt expires, a later
dead letter under the same delivery key belongs to a new ReceiptId; consumers distinguish
that observed generation rather than treating MessageId as permanent receipt evidence.

GetAsync returns metadata for a currently dead-lettered, unprocessed row, or null for missing,
invisible, pending, redriven or completed work. Results include identity, wire alias/version,
ReceiptId, revision, safe failure code, counts and lifecycle times. They exclude payload, tenant,
correlation/causation, tracing and exception text. Inspection takes no processing claim or
row lock; its observed revision can become stale immediately.

List/Get are SQL reads in the caller's transaction. They see the rows the login can see under
PostgreSQL grants and RLS; EF query filters don't apply. When an EF caller begins the
transaction through its context, the consumer's existing EF interceptor still sets up
transaction-start RLS. SELECT authority suffices for
inspection; retry needs its existing UPDATE grants. Retry uses native SQL as well, so EF query
filters are not its authorization boundary. Authorize every invocation and establish admitted
tenant context/appropriate credentials before use.

Retried means a dead-lettered, unprocessed row at the observed ReceiptId and revision became
eligible at database now. It clears dead-letter state, resets only the cycle count, increments revision/redrive count and
records last-redrive time. Receipt-generation failure history and last-failure diagnostics remain. NotApplied means
missing/invisible, not dead-lettered, completed or stale state. SQL faults/cancellation throw. The
complete envelope, delivery identity, schema, receipt and diagnostic fields remain unchanged.

The conditional UPDATE uses ordinary row locking. A qualifying locked row waits and rechecks
after the competing transaction. Requests for the same receipt generation/revision apply at most once. Active work outside
the dead-letter state is inapplicable and may return NotApplied immediately; retry does not interrupt a processor.
Stale requests cannot reopen a later dead-letter state, including a new receipt under the same
key after expiry. After response loss, reuse the original ReceiptId/revision pair; obtaining
new tokens requires a new consumer operator-policy decision. Empty receipt tokens reject and
no revision-only retry overload remains.

A later processor repeats current admission/decoding/business rules. Permanent conflicts can
be dead-lettered again. Equivalent intake still deduplicates dead-lettered, redriven and completed rows;
incompatible envelope reuse conflicts while the evidence remains. Separately authorized
[processed-receipt cleanup](inbox-retention.md) ends duplicate/content evidence and permits
new intake/execution. No external exactly-once guarantee follows.
Operator identity, approval/audit records, logs and presentation remain consumer policy. No generic
administration framework or audit store is supplied; the store provides bounded metadata reads
and one conditional retry. It provides no payload editor, discard or mark-processed operation.

## Schema and grants

The package's [inbox DDL](../Gloaming.Messaging.Postgres/README.md#tables) creates zero-default
nonnegative bigint `revision`, `failure_count`,
`failures_since_redrive` and `redrive_count`; nullable `last_failed_at`, `dead_lettered_at` and
`last_redriven_at` timestamps; and nullable varchar(128) `last_failure_code`. Native constraints
enforce counts and consistent metadata. The candidate index excludes dead letters, and a partial
lookup index on `(subscription_key, producer_key, dead_lettered_at, message_id)` covers rows
where `processed_at IS NULL AND dead_lettered_at IS NOT NULL`. Processed-receipt retention
requires the immutable nonnull UUID `receipt_id`, with a native `gen_random_uuid()` default and
a nonempty constraint. The Rendering, Inventory and Sales migrations create this shape from the
DDL. Native recovery uses SQL without consulting EF mappings or applying EF query filters.
Native/bulk writes remain privileged.

Apply consumer-owned migrations before deploying the binary that uses them. Every processor and
operator of one inbox runs the same Gloaming release; mixed releases and rollback across a schema
change are unsupported. Before 1.0, a release need not read rows that an earlier release stored
([pre-1.0 versions](../../../docs/compatibility.md#pre-10-versions)).
Cleanup is covered in [processed-inbox retention](inbox-retention.md).

Restricted processors need SELECT plus UPDATE of `processed_at`, `available_at`, `revision`,
`failure_count`, `failures_since_redrive`, `last_failed_at`, `last_failure_code`, `dead_lettered_at`.
Recovery also needs its retry fields including `redrive_count`, `last_redriven_at`.
Column-restricted inspection/retry roles also need `receipt_id` SELECT; full inbox SELECT
covers it, and it implies no INSERT, UPDATE or DELETE authority. Column grants cannot
distinguish trusted processor SQL from arbitrary SQL issued by the credential holder. Review
application authority and RLS explicitly.

Restricted roles need explicit grants; finite provisioning is not a role reconciler and startup
performs no DDL.
[Sales setup](../../../samples/Wholesale/Worker/Broker/sales-inbox-rls.md) and the
[operator fixture](../tests/Fixtures/InboxHost/README.md) show consumers.
[Processed cleanup](inbox-retention.md) preserves unprocessed/dead-lettered work.
Payload editing and global execution caps remain unsupported.
[Schema compatibility](schema-compatibility.md) retains consumer rollout policy.
