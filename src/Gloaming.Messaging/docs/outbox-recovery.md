# Outbox dead letters and operator retry

PostgreSQL dispatch durably accounts for publisher and retained-envelope rebuild failures.
An independently registered store provides bounded metadata inspection and
revision-conditional retry of the same retained message. Publication still
runs outside the database transaction. Dead letters stop future claims; they cannot retract
acceptance or cancel an obsolete publisher still running after lease expiry.

## Consumer failure policy

```csharp
services.AddPostgresOutboxDispatcher<ExportDbContext, HttpCommandPublisher>(
    ExportDbContext.Outbox, new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));
services.AddOutboxFailurePolicy<ExportDbContext, ExportOutboxFailurePolicy>();
```

Implement `IOutboxFailurePolicy<TStore>.Decide(OutboxFailure)`. Return
`new OutboxFailureDecision.RetryAfter(nonnegativeDelay, safeCode)` or
`new OutboxFailureDecision.DeadLetter(safeCode)`. One scoped policy belongs to one owning
context/table; duplicate registrations reject. The input supplies the unchanged envelope,
original publisher exception and proposed lifetime/cycle counts including this observation.
The consumer interprets route, wire contract and transport exception types.

Decide synchronously without I/O or business mutation. Use safe, nonblank codes of at most
128 UTF-16 code units, never exception text, payload or credentials. Codes must also meet the
[PostgreSQL text requirements](../Gloaming.Messaging.Postgres/README.md#failure-codes).
Null/invalid decisions, policy exceptions and overflow fail accounting. These are trusted
consumer-code obligations, not a sandbox against database misuse.

Omission retains indefinite retry by the existing nonnegative OutboxDispatchOptions.RetryDelay,
with code `publication-failed` (`MessagingFailureCodes.PublicationFailed`) and durable
observations. There is no default publisher-failure threshold.
[Exports' policy](../tests/Fixtures/OutboxHost/ExportOutboxFailurePolicy.cs) illustrates consumer
HTTP classification and a three-observation cycle budget; it does not govern RabbitMQ.
The registered dispatcher resolves the policy from DI; a directly constructed
`PostgresOutboxDispatcher<TStore>` takes it as a constructor argument.

## Counts, leases and uncertain outcomes

| Field | Meaning |
| --- | --- |
| Attempts | Committed claims, including abandoned claims and acceptance followed by completion failure. |
| FailureCount | Lifetime committed observations of publisher exceptions and envelope rebuild failures under a valid claim. |
| FailuresSinceRedrive | Those observations since the latest applied operator retry. |
| Revision | Advances with committed claim, completion, failure accounting and operator retry. |
| RedriveCount | Applied operator retries; does not count repeated stale requests. |

An observed publisher exception is not confirmed transport rejection. A receiver may accept
before its response is lost. Claims abandoned by death/cancellation, stale publishers and
unconfirmed accounting need not increment failures. A consumer budget caps recorded
observations, not all executions or accepted deliveries.

Dispatch commits an eligible row's fresh token, expiry, Attempts and Revision before rebuilding
the envelope. If the retained values fail JSON decoding or current OutgoingMessage admission,
the dispatcher does not call the publisher or publication policy. It uses the same fenced
accounting transaction to dead-letter the row with `materialization-failed`
(`MessagingFailureCodes.MaterializationFailed`) and returns
`FailureRecorded`. Provider or commit faults while claiming are not rebuild failures. Redriving an
unrepaired envelope repeats current validation and can dead-letter it again; a corrupt route
that cannot be selected by the operator store requires native repair.

Dispatch holds no database transaction/row lock across transport work. The publisher's token
is cancelled after three quarters of LeaseDuration, measured from before the claim; a
publication cancelled by that deadline is an ordinary failure with a `TimeoutException`, so
it is charged, the policy decides and the row's availability moves. After a publisher
exception, a short ReadCommitted transaction locks the still-current unexpired claim, reads
counts and invokes policy. The final UPDATE for either failure path rechecks identity, token,
undispatched/non-dead-lettered state and database-clock expiry. Lock acquisition does not
renew the lease. It increments failure counts/revision, records safe code/database time,
sets delayed availability or dead-letter time, and clears the lease atomically. Lost or
expired claims make no accounting change; a publisher that ignores its cancelled token can
still outlast the lease and lose its claim. A result is a durable outcome and an exception
means no durable outcome is known: a recorded failure returns `FailureRecorded`, and a failure
whose fence was already lost returns `ClaimLost`. The dispatcher logs the publication failure
once either way.

After normal publication return, completion locks the current row and rechecks the same
fence at its final write. Published requires observed completion commit; zero changed rows
returns ClaimLost. Completion SQL/commit failures throw OutboxCompletionException
([completion faults](#accounting-and-completion-faults-supervision)). A lease can expire while
waiting for a lock; both completion and accounting recheck after that wait. Competing
dispatchers skip locked rows and can process unrelated work during accounting.

Publication cancellation retains the claim for expiry. Successful acceptance followed by uncommitted
completion failure can redeliver the same MessageId/envelope after expiry. A missing commit
response can instead leave completion or accounting committed. Inspect fresh storage; do
not infer rollback or issue an unconditional recovery write. An obsolete publisher can
still accept externally after successor dead-lettering/operator retry, but its database
completion/accounting cannot change the successor's state. Receiver deduplication remains
necessary. No external exactly-once, global execution cap, FIFO or bounded shutdown guarantee.

Fresh database scopes do not repair a permanently closed native broker channel. The
[standalone worker's consumer policy](worker-recovery.md) observes terminal session loss,
stops and requires supervised fresh-process restart. Temporary native resource alarms retain
ordinary publication retry. Cancellation/teardown leaves acceptance ambiguous and does not
release a claim early or change this accounting/completion protocol.

## Accounting and completion faults, supervision

Lock/read, policy/validation, metadata SQL or accounting-commit failure throws
OutboxFailureAccountingException, derived from AggregateException. MessageId identifies the
retained work; PublicationFailure preserves the original publisher or rebuild error, and
AccountingFailure preserves the accounting error, also in that order in InnerExceptions.
Accounting is unconfirmed, not necessarily uncommitted.
The operation disposes its transaction without a second accounting attempt or
unconditional lease release.

After the publisher returns normally, failure starting, executing, committing or disposing
the completion transaction throws OutboxCompletionException. MessageId identifies the retained
work and InnerException preserves the original error. It means completion was not confirmed;
the transaction may already have committed. It never invokes publication policy, consumes the
failure budget, marks a dead letter or releases the lease with a compensating write.
ClaimLost remains an ordinary result for a lost/expired fence; it does not fault the worker.

AddOutboxWorker logs a distinct critical diagnostic and faults without another dispatch
poll on either exception. Native HostOptions.BackgroundServiceExceptionBehavior governs the
host: StopHost begins host shutdown; Ignore leaves this worker faulted and does not restart
it. The library installs no host-wide option. Direct dispatcher callers own equivalent
supervision. For example, the executable outbox test host explicitly selects:

```csharp
services.AddOutboxWorker<ExportDbContext>(
    new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1)),
    EfMessaging.OpenDispatchConnectionAsync<ExportDbContext>);
services.Configure<HostOptions>(options =>
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost);
```

Callable consumers can catch OutboxCompletionException, record its MessageId, suspend that
dispatch lane and inspect fresh storage after repair. Native completion SQL/IO errors are its
InnerException. Publication-stage requested cancellation throws OperationCanceledException and
retains the claim. Once the publisher has returned or thrown, completion and failure accounting
run with `CancellationToken.None`: cancelling them cannot undo the publication or the failure,
so requested cancellation or worker shutdown waits for these bounded writes (each statement is
bounded by the command timeout; the host's shutdown timeout still ends the process). The
optional worker treats `FailureRecorded` and `ClaimLost` as found work and polls again at once,
without a second log entry; the recorded retry delay holds back the failed message. A
publisher failure whose fence is already gone returns `ClaimLost` and does not throw. The
remaining exceptions mean no durable outcome is known: claim and other storage faults keep
FailureDelay and fresh scopes, and requested cancellation stops the worker. A zero retry delay
makes a failed message eligible again at once, so the worker retries it without pause, with
one Error entry per attempt, while it keeps failing.

Repair the failing dependency and inspect fresh state before restarting dispatch. A retained abandoned claim
waits for expiry. A dead letter requires separately authorized retry; restarting a worker
does not retry stopped work. A completed row needs no action. An undispatched row can publish
again after expiry with the same identity/payload. The existing dead-letter Retry is inapplicable
to both pending and completed work. There is no recovery command for completion faults.

Stopping one worker contains its polling loop. Other dispatchers or an external supervisor
that repeatedly restarts an unrepaired host can still repeat accepted deliveries after expiry,
without consuming the failure budget. Host exit code,
alerting, readiness, process restart policy and progress while the worker is stopped remain
consumer responsibilities.

## Authorized inspection and retry

```csharp
services.AddPostgresOutboxDeadLetters<ExportDbContext>(ExportDbContext.Outbox);

// Authenticate/authorize first; select the permitted route in consumer code.
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var page = await deadLetters.ListAsync(transaction.GetDbTransaction(),
    "exports.render", new(PageSize: 25), cancellationToken);
var item = await deadLetters.GetAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, cancellationToken);
var result = await deadLetters.RetryAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, observedRevision, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

IOutboxDeadLetters requires no producer, publisher or worker. Each operation runs SQL on the
caller's open transaction, without an ambient transaction, and the caller commits. Any
transaction on the outbox's database works: a Dapper caller passes its own, and an EF caller
passes the one it began through its context. The registered store is scoped. Dispatch
instead takes an open connection without a transaction. Resolving a store grants no application
or database authority.

List/Get read detached metadata for undispatched dead letters in one exact route. Results
exclude payload, tenant, correlation/causation, tracing, exception text and lease tokens.
Get returns null for missing, invisible, wrong-route, pending, retried or completed work.
Inspection takes no processing claim or row lock; its revision may become stale immediately.
The reads see the rows the login can see under native grants/RLS; EF query filters don't apply.

OutboxDeadLetterQuery supports PageSize 1–100 (default 50), an optional exact nonblank
FailureCode of at most 128 UTF-16 code units that PostgreSQL can store as text, and an opaque
After continuation. Ordering uses database dead-letter time then PostgreSQL UUID order.
At most PageSize + 1 metadata rows
are fetched. NextCursor binds the outbox schema/table, exact route and code filter; malformed,
unsupported or mismatched tokens reject before database work. Page size may change.

Paging observes live state, without a total count or multi-page snapshot. Retried rows
disappear; re-dead-lettered messages may move forward and appear again. A continuation may
return an empty page after concurrent changes. Cursors are positions, not authorization;
the consumer maintains the same admitted RLS/credential context across calls.
Inbox and outbox dead letters share one private keyset pager. Their public stores, DTOs,
retry conditions and transaction protocols remain distinct.

Retry conditionally updates the route/message at the supplied revision only while
undispatched, dead-lettered and without a current lease. It clears dead-letter state,
sets availability to database now, resets only FailuresSinceRedrive, increments revision/
RedriveCount and records LastRedrivenAt. Attempts, lifetime failures, last-failure evidence,
queued time and every envelope field remain unchanged. A subsequent dispatcher repeats
current publisher validation; operator retry cannot force acceptance or completion.

Retried means eligibility was written in the caller's transaction; it takes effect when the
caller commits. NotApplied covers missing/invisible,
wrong-route, active/pending, completed or stale work. Ordinary row locking makes qualifying
updates wait and recheck; same-revision requests apply once. A stale repetition cannot
reopen a later dead letter. After response loss, repeat the original revision; choosing a
new revision is a new consumer operator-policy decision. SQL faults/cancellation throw.
Native retry SQL does not use EF query filters as an authority boundary. Authorize every
call and establish appropriate credentials/RLS context before invocation.

## Schema, grants and deployment

The package's [outbox DDL](../Gloaming.Messaging.Postgres/README.md#tables) creates zero-default
bigint `revision`, `failure_count`, `failures_since_redrive` and `redrive_count` columns,
nullable `last_failed_at`, `dead_lettered_at` and `last_redriven_at` timestamps, and
varchar(128) `last_failure_code`. Constraints enforce nonnegative counts, cycle <= lifetime <=
Attempts, consistent failure/redrive metadata, completion/dead-letter exclusion, and no lease
on either stopped or completed work. The candidate index excludes dead letters; a partial
`(destination, dead_lettered_at, message_id)` index supports inspection. Enqueue, dispatch and
recovery use SQL without consulting EF mappings or applying EF query filters. Native/bulk
writes are privileged.

New recovery fields start at zero/null. Apply migrations and reviewed restricted grants before
deploying. Every dispatcher and operator of one outbox runs the same Gloaming release; mixed
releases and rollback across a schema change are unsupported. Before 1.0, a release need not
read rows that an earlier release stored
([pre-1.0 versions](../../../docs/compatibility.md#pre-10-versions)). Workers perform no DDL.

Dispatch needs SELECT plus UPDATE on lease_token, lease_until, attempts, available_at,
dispatched_at, revision, failure_count, failures_since_redrive, last_failed_at,
last_failure_code and dead_lettered_at. It does not need operator-only redrive_count or
last_redriven_at UPDATE. [Restricted Sales setup](../../../samples/Wholesale/Worker/Broker/sales-outbox-dispatch.md)
verifies the actual effective grants, including PUBLIC/inherited privileges. Finite
provisioning does not reconcile roles; changing an existing role's grants is an explicit owner
action.

Restricted producers need INSERT on the outbox and no SELECT: enqueue inserts with SQL and
reads nothing back, so it needs no payload SELECT or outbox lifecycle UPDATE either. The
restricted Sales reply producer's outbox reads are scoped to its operation tenant, so it cannot
read another tenant's rows.

SELECT-only credentials can inspect. Retry additionally needs UPDATE on dead_lettered_at,
available_at, failures_since_redrive, revision, redrive_count and last_redriven_at, plus SELECT
on metadata and predicate columns including dispatched_at/lease_token/lease_until. A restricted operator
can use these column grants without payload SELECT. Column privileges do not enforce the
legal lifecycle protocol: a credential able to set dead_lettered_at can issue arbitrary SQL
to clear it. Database grants/RLS and trusted application authority remain separate obligations.

The [outbox host fixture](../tests/Fixtures/OutboxHost/README.md) supplies fixed-route
operator endpoints and HTTP policy. Provider/process tests cover native completion/accounting
supervision, cancellation, backend loss and fresh-process recovery. Payload editing,
completed-message replay, lease renewal and a generic administration framework remain unsupported.

Read-only [backlog snapshots](outbox-observability.md) are separately available without
acquiring claims or retry authority. Counts are observations; their age does not resolve
transport/completion uncertainty.

[Completed-outbox retention](outbox-retention.md) is a separately authorized maintenance
operation. It never deletes pending/dead-letter work or gives dispatchers deletion authority.
Deleting sender history does not alter receiver deduplication or retract external acceptance.
