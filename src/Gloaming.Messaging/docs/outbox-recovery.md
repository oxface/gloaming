# Outbox dead letters and operator redrive

[Dispatch](outbox.md#dispatch) durably accounts for publisher and retained-envelope rebuild
failures on every storage package. An independently registered store provides bounded metadata
inspection and revision-conditional redrive of the same retained message. Publication still runs
outside the database transaction. Dead letters stop later claims; they cannot retract acceptance
or cancel an obsolete publisher still running after lease expiry.

## Consumer failure policy

```csharp
services.AddPostgresOutboxDispatcher<ExportDbContext, HttpExportPublisher>(
    ExportDbContext.Outbox, new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5)));
services.AddOutboxFailurePolicy<ExportDbContext, ExportFailurePolicy>();
```

Implement `IOutboxFailurePolicy<TStore>.Decide(OutboxFailure)`. Return
`new FailureDecision.RetryAfter(nonnegativeDelay, safeCode)` or
`new FailureDecision.DeadLetter(safeCode)`. One scoped policy belongs to one owning
context/table. The input supplies the unchanged envelope, original publisher exception and
proposed lifetime/cycle counts including this observation. The consumer interprets route, wire
contract and transport exception types. The registered dispatcher resolves the policy from DI; a
directly constructed dispatcher takes it as a constructor argument.

Decide synchronously without I/O or business mutation, and return codes that follow the
[failure-code rules](../Gloaming.Messaging/README.md#failure-codes). Null/invalid decisions,
policy exceptions and overflow fail accounting. These are trusted consumer-code obligations, not
a sandbox against database misuse. A zero delay makes the message eligible again at once; under
the optional worker it then runs without pause
([zero retry delay](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract)).

Without a policy, retry continues indefinitely after the nonnegative
`OutboxDispatchOptions.RetryDelay`, with code `publication-failed`
(`MessagingFailureCodes.PublicationFailed`) and durable observations. There is no default
publisher-failure threshold. A policy for an HTTP publisher might classify transport failures and
stop after three observations per cycle:

```csharp
public sealed class ExportFailurePolicy : IOutboxFailurePolicy<ExportDbContext>
{
    public FailureDecision Decide(OutboxFailure failure) =>
        failure.Exception switch
        {
            InvalidDataException => new FailureDecision.DeadLetter("export-unsupported"),
            TimeoutException or TaskCanceledException or HttpRequestException
            {
                StatusCode: null or HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError,
            } => failure.FailuresSinceRedrive < 3
                ? new FailureDecision.RetryAfter(TimeSpan.FromSeconds(1), "export-transient")
                : new FailureDecision.DeadLetter("export-retry-limit"),
            _ => new FailureDecision.DeadLetter("export-review-required"),
        };
}
```

## Counts, leases and uncertain outcomes

| Field | Meaning |
| --- | --- |
| Attempts | Committed claims, including abandoned claims and acceptance followed by completion failure. |
| FailureCount | Lifetime committed observations of publisher exceptions and envelope rebuild failures under a valid claim. |
| FailuresSinceRedrive | Those observations since the latest applied operator redrive. |
| Revision | Advances with committed claim, completion, failure accounting and operator redrive. |
| RedriveCount | Applied operator redrives; does not count repeated stale requests. |

An observed publisher exception is not confirmed transport rejection. A receiver may accept
before its response is lost. Claims abandoned by death/cancellation, stale publishers and
unconfirmed accounting need not increment failures. A consumer budget caps recorded
observations, not all executions or accepted deliveries.

[Dispatch](outbox.md#dispatch) commits the claim before rebuilding the envelope. If the retained
values fail JSON decoding or current OutgoingMessage admission, the dispatcher does not call the
publisher or publication policy. It uses the same fenced accounting transaction to dead-letter
the row with `materialization-failed` (`MessagingFailureCodes.MaterializationFailed`) and returns
`FailureRecorded`. Provider or commit
faults while claiming are not rebuild failures. Redriving an unrepaired envelope repeats current
validation and can dead-letter it again; a corrupt route that cannot be selected by the operator
store requires native repair.

A publication cancelled by the [publication budget](outbox.md#dispatch) is an ordinary failure,
so it is charged, the policy decides and the row's availability moves. After a publisher
exception, the policy decides on the counts the claim returned, which nothing else changes while
the row carries the claim's lease token. One UPDATE under that token, in a short transaction,
increments failure counts/revision, records safe code/database time, sets delayed availability or
dead-letter time, and clears the lease atomically, whether or not the lease has expired: the token
is the [dispatch fence](outbox.md#dispatch). When a successor has replaced the token, the policy is
still asked, but its valid decision is dropped, nothing changes and the result is `ClaimLost`; a
policy that throws or returns no valid decision ends in `OutboxFailureAccountingException` there
too. The dispatcher logs the publication failure once, whether the result is `FailureRecorded` or
`ClaimLost`.

A successor can claim the row while completion or accounting waits for its row lock; the waiting
statement then evaluates the token against the row the successor commits and changes nothing. On
PostgreSQL and SQL Server competing dispatchers skip locked rows and can process unrelated work
during accounting; on SQLite every step waits for the database write lock
([SQLite limits](../Gloaming.Messaging.Sqlite/README.md#limits)).

Publication cancellation retains the claim for expiry. Successful acceptance followed by
uncommitted completion failure can redeliver the same MessageId/envelope after expiry. A missing
commit response can instead leave completion or accounting committed. Inspect fresh storage; do
not infer rollback or issue an unconditional recovery write. An obsolete publisher can
still accept externally after successor dead-lettering/operator redrive, but its database
completion/accounting cannot change the successor's state. Receiver deduplication remains
necessary.

Fresh database scopes do not repair a permanently closed native broker channel. The
[standalone worker's consumer policy](worker-recovery.md) observes terminal session loss,
stops and requires supervised fresh-process restart. Temporary native resource alarms keep
ordinary publication retry. Cancellation/teardown leaves acceptance ambiguous and does not
release a claim early or change this accounting/completion protocol.

## Accounting and completion faults, supervision

Policy/validation, metadata SQL or accounting-commit failure throws
`OutboxFailureAccountingException`. MessageId identifies the retained work; PublicationFailure,
also the InnerException, preserves the original publisher or rebuild error, AccountingFailure
preserves the accounting error, and `ToString` describes both. Accounting is unconfirmed, not
necessarily uncommitted. The operation disposes its transaction without a second accounting attempt
or unconditional lease release.

After the publisher returns normally, failure starting, executing, committing or disposing
the completion transaction throws `OutboxCompletionException`. MessageId identifies the retained
work and InnerException preserves the original error. It means completion was not confirmed;
the transaction may already have committed. It never invokes publication policy, consumes the
failure budget, marks a dead letter or releases the lease with a compensating write.
ClaimLost remains an ordinary result for a claim a successor replaced; it does not fault the worker.

Publication-stage requested cancellation throws `OperationCanceledException` and retains the
claim. A publisher that uses the database can see its cancelled statement reported as a failure, as
SqlClient does. So once the caller has cancelled, a publisher's exception with a `DbException` in
its chain is a cancellation too: it becomes the inner exception and no failure is recorded. This has
two limits. A real database error that the publisher throws after the cancellation is not counted
either. SqlClient can also, rarely, report a cancelled command as an
`InvalidOperationException`, also inside EF's `DbUpdateException`; that is still recorded as a
failure. Any other exception stays a failure, also after the cancellation. An EF store of Gloaming
that the publisher calls reports its own cancelled call as a cancellation. Once the publisher has
returned or thrown, completion and failure accounting run with `CancellationToken.None`: cancelling
them cannot undo the publication or the failure, so requested cancellation waits for these bounded
writes (each statement is bounded by the command timeout; the host's shutdown timeout still ends the
process).

For what the optional outbox worker does on either exception, see the
[worker contract](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract): it
logs a critical entry naming the MessageId, waits its failure delay and dispatches on. Direct
dispatcher callers own equivalent supervision: record the MessageId from either exception, keep
dispatching or back off as they choose, and inspect fresh storage after repair.

Repair the failing dependency and inspect fresh state; a running worker resumes on its own. A
retained abandoned claim waits for expiry. A dead letter requires a separately authorized redrive;
dispatching does not retry stopped work. A completed row needs no action. An undispatched row can
publish again after expiry with the same identity/payload. A dead-letter redrive is inapplicable to
both pending and completed work; there is no recovery command for completion faults.

While completion stays broken, each attempt claims the eligible message due first, publishes it
and fails to complete it, leaving it leased. The next attempt, one failure delay later, takes
the next eligible message only while the earlier leases are live; once the first lease expires,
that message is claimed and published again. The worker therefore cycles over the first-due
messages it can claim within one `LeaseDuration`, about one per `FailureDelay`, republishing each
after every lease expiry, and the messages behind them are not published. When `FailureDelay` is
at least `LeaseDuration`, every attempt republishes the first-due message and none behind it is
published. A completion whose response was lost committed after all: that message is dispatched
and leaves the cycle. None of this consumes the failure budget, as with other dispatchers or a
restarted host. Alerting on the critical entry, readiness, process restart policy and host exit
code remain consumer responsibilities.

## Authorized inspection and redrive

```csharp
services.AddPostgresOutboxDeadLetters<ExportDbContext>(ExportDbContext.Outbox);

// Authenticate/authorize first; select the permitted route in consumer code.
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var page = await deadLetters.ListAsync(transaction.GetDbTransaction(),
    "exports.render", new(PageSize: 25), cancellationToken);
var item = await deadLetters.GetAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, cancellationToken);
var result = await deadLetters.RedriveAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, observedRevision, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

An HTTP operator endpoint is consumer code. Here the authorization policy runs before the
endpoint resolves the store, and a stale or inapplicable request is a conflict:

```csharp
app.MapPost("/operations/outbox/{messageId:guid}/redrive", async (Guid messageId,
    long expectedRevision, ExportDbContext database,
    IOutboxDeadLetters<ExportDbContext> deadLetters, CancellationToken cancellationToken) =>
{
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var result = await deadLetters.RedriveAsync(transaction.GetDbTransaction(), "exports.render",
        messageId, expectedRevision, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return result == DeadLetterRedriveResult.Redriven ? Results.NoContent() : Results.Conflict();
}).RequireAuthorization("outbox-operator");
```

IOutboxDeadLetters requires no producer, publisher or worker. Each operation runs SQL on the
caller's open transaction, and the caller commits. Any transaction on the outbox's database
works: a Dapper caller passes its own, and an EF caller passes the one it began through its
context. The registered store is scoped. Resolving a store grants no application or database
authority.

List/Get read detached metadata for undispatched dead letters in one exact route. Results
exclude payload, tenant, correlation/causation, tracing, exception text and lease tokens.
Get returns null for missing, invisible, wrong-route, pending, redriven or completed work.
Inspection takes no processing claim or row lock; its revision may become stale immediately.
The reads see the rows the login can see under database grants and row security, where the
database has them; EF query filters don't apply.

### Dead-letter queries

Dead-letter queries, outbox and inbox alike, take a PageSize of 1–100 (default 50), an optional
exact FailureCode, which must be a valid [failure code](../Gloaming.Messaging/README.md#failure-codes),
and an opaque After continuation. Ordering is database dead-letter time then message ID (each
database's own UUID ordering), and at most PageSize + 1 metadata rows are fetched. NextCursor
binds the store kind (outbox or inbox), the table's schema and name, the exact lane and the code
filter; malformed, unsupported or mismatched tokens reject before database work. Page size may
change between pages. Paging observes live state, without a total count or multi-page snapshot:
redriven rows disappear, re-dead-lettered messages may move forward and appear again, and a
continuation may return an empty page after concurrent changes. In an unchanged result set, tied
timestamps page without skipping or repeating rows. Cursors are positions, not authorization;
the consumer keeps the same admitted credential and row-security context across calls. The public
[`DeadLetterPageRequest`](../Gloaming.Messaging/README.md#shared-storage-rules) enforces this
contract for every storage package.

### Operator redrive

A redrive conditionally updates the route/message at the supplied revision only while
undispatched, dead-lettered and without a current lease. It clears dead-letter state,
sets availability to database now, resets only FailuresSinceRedrive, increments revision/
RedriveCount and records LastRedrivenAt. Attempts, lifetime failures, last-failure evidence,
queued time and every envelope field remain unchanged. A subsequent dispatcher repeats
current publisher validation; operator redrive cannot force acceptance or completion.

Redriven means eligibility was written in the caller's transaction; it takes effect when the
caller commits. NotApplied covers missing/invisible, wrong-route, active/pending, completed or
stale work. Ordinary row locking makes qualifying updates wait and recheck; same-revision
requests apply once. A stale repetition cannot reopen a later dead letter. After response loss,
repeat the original revision; choosing a new revision is a new consumer operator-policy
decision. SQL faults/cancellation throw. Native redrive SQL does not use EF query filters as an
authority boundary. Authorize every call and establish appropriate credentials/row-security
context before invocation.

## Schema, grants and deployment

The storage package's outbox DDL
([PostgreSQL](../Gloaming.Messaging.Postgres/README.md#tables),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#tables),
[SQLite](../Gloaming.Messaging.Sqlite/README.md#tables)) creates zero-default `revision`,
`failure_count`, `failures_since_redrive` and `redrive_count` counts, nullable `last_failed_at`,
`dead_lettered_at` and `last_redriven_at` times, and a `last_failure_code` of at most 128
characters. Constraints enforce nonnegative counts, cycle <= lifetime <= Attempts, consistent
failure/redrive metadata, completion/dead-letter exclusion, and no lease on either stopped or
completed work. The candidate index excludes dead letters; a partial
`(route_key, dead_lettered_at, message_id)` index supports inspection. Native/bulk writes are
privileged.

Apply migrations and reviewed restricted grants before deploying. Every dispatcher and operator
of one outbox runs the same Gloaming release; mixed releases and rollback across a schema change
are unsupported. Before 1.0, a release need not read rows that an earlier release stored
([pre-1.0 versions](../../../docs/compatibility.md#pre-10-versions)). Workers perform no DDL.

On PostgreSQL, where the proofs establish these grants, dispatch needs SELECT plus UPDATE on
lease_token, lease_until, attempts, available_at,
dispatched_at, revision, failure_count, failures_since_redrive, last_failed_at,
last_failure_code and dead_lettered_at. It does not need operator-only redrive_count or
last_redriven_at UPDATE. The
[dispatch tests](../tests/MessagingOutboxPostgres.IntegrationTests/DispatchTests.cs) publish, retry
and dead-letter on a login with exactly these grants. Checking a login's effective privileges,
including PUBLIC and inherited ones, is consumer policy: the library checks no grants.

Restricted producers need INSERT on the outbox and no SELECT: enqueue inserts with SQL and
reads nothing back, so it needs no payload SELECT or outbox lifecycle UPDATE either. The
[producer tests](../tests/MessagingOutboxPostgres.IntegrationTests/ProducerTests.cs) enqueue with
that grant alone under a tenant policy, which refuses another tenant's message.

SELECT-only credentials can inspect. A redrive additionally needs UPDATE on dead_lettered_at,
available_at, failures_since_redrive, revision, redrive_count and last_redriven_at, plus SELECT
on metadata and predicate columns including dispatched_at/lease_token/lease_until. A restricted
operator can use these column grants without payload SELECT. Column privileges do not enforce the
legal lifecycle protocol: a credential able to set dead_lettered_at can issue arbitrary SQL
to clear it. Database grants/row security and trusted application authority remain separate
obligations.

Provider/process tests cover native completion/accounting
supervision, cancellation, backend loss and fresh-process recovery. Read-only
[backlog snapshots](outbox-observability.md) and separately authorized
[completed-outbox retention](outbox-retention.md) have their own contracts.
