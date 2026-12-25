# Inbox dead letters and operator redrive

Inbox processing records confirmed failures durably, supports consumer-selected dead-letter
state, and provides separately registered redrive of the unchanged retained delivery. This extends
[ordinary inbox processing](inbox.md) on every storage package. The comparable
[outbox recovery](outbox-recovery.md) keeps its separate lease-fenced publication protocol.
A dead letter is the original retained row in a stopped state, not a second physical queue.

## Consumer classification and stop policy

```csharp
services.AddPostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, retryDelay: TimeSpan.FromSeconds(1));
services.AddInboxFailurePolicy<RenderDbContext, RenderInboxFailurePolicy>();
```

Implement `IInboxFailurePolicy<TStore>.Decide(InboxFailure)`. Return either
`new FailureDecision.RetryAfter(nonnegativeDelay, safeCode)` or
`new FailureDecision.DeadLetter(safeCode)`. A zero delay makes the delivery eligible again at
once; under the optional worker it then runs without pause
([zero retry delay](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract)).
The [rendering policy](../samples/Delivery/Rendering/RenderInboxFailurePolicy.cs)
classifies PostgreSQL serialization/deadlock failures and command conflicts. Its three-failure
budget, delay and codes are consumer choices, not library defaults.

The policy is scoped, and a store has one for all its subscriptions: a store with several
subscriptions branches on `InboxFailure.SubscriptionKey`. It receives the original exception,
subscription, retained envelope and proposed counts including this failure. Decide synchronously
without I/O or business mutation, and return codes that follow the
[failure-code rules](../Gloaming.Messaging/README.md#failure-codes). Invalid/null decisions and
policy exceptions abort accounting, preserving both errors in `InboxFailureAccountingException`.
These are trusted application-code obligations, not a sandbox against context misuse.

Without a policy, handler and completion failures retry indefinitely after the processor's
nonnegative `retryDelay`, with technical code `processing-failed`
(`MessagingFailureCodes.ProcessingFailed`). A failed save in an `EfInboxHandler` is a handler
failure.

A provider read error is not evidence of a bad envelope and does not enter failure accounting.
If the retained values were read but cannot be materialized as an IncomingMessage, the processor
dead-letters the row with `materialization-failed` (`MessagingFailureCodes.MaterializationFailed`)
under the original delivery lock, without a savepoint, handler or policy: the same retained values
would fail again on every selection. It logs the message ID only, because validation messages can
describe retained values, and returns `FailureRecorded`, which the caller's commit makes durable.
Later deliveries remain eligible. Repair the row, then use operator redrive; a redrive without
repair repeats the same materialization and accounting.

## What commits after a failure

The processor acquires its delivery lock **before** establishing a native savepoint.
Handler/completion failure rolls local work back to that savepoint, including earlier
executed saves and outgoing SQL. The original delivery lock remains held. Parameterized native
SQL records only the failure decision/metadata in the surviving transaction, which the caller
then commits. Failed tracked proposals are never saved again; dispose the entire scope.

FailureCount is committed failure observations within the retained receipt generation.
FailuresSinceRedrive counts them since the latest applied redrive. Both increment once with
Revision, LastFailedAt and LastFailureCode. A delayed retry sets AvailableAt; dead-letter state sets
DeadLetteredAt and excludes selection. Success retains failure/redrive evidence and increments
revision with completion. Recorded times come from the database clock (on SQLite, the host
clock).

A recorded failure is an outcome: the processor returns `FailureRecorded` and logs it once with
the original handler or completion exception. Dead-letter state is not Processed. An exception
from `ProcessNextAsync` means no outcome is known; the caller rolls back.

Rollback, policy or metadata SQL failure throws `InboxFailureAccountingException`. Its
SubscriptionKey/ProducerKey/MessageId identify the retained delivery; ProcessingFailure, also the
InnerException, and AccountingFailure preserve the original errors, and `ToString` describes both;
[inbox handler obligations](inbox.md#separate-local-processing) cover a handler that ends the step's
transaction. The failure was not recorded: accounting runs in the
caller's uncommitted transaction, so roll it back, as disposal does. A failure of the caller's
commit is an ordinary exception, not this one: a lost commit response may still leave the outcome
committed. No later transaction writes retry metadata after releasing the lock, so an obsolete
attempt cannot overwrite a successor. On PostgreSQL and SQL Server other processors skip the
locked delivery and process unrelated work, including while rollback/accounting is in progress;
on SQLite every step waits for the database write lock
([SQLite limits](../Gloaming.Messaging.Sqlite/README.md#limits)).

Cancellation of the handler or its save, connection loss and process death do not guarantee a
recorded failure. A driver can report a cancelled statement as a failure, as SqlClient does. So once
the caller has cancelled, a handler's exception with a `DbException` in its chain is a cancellation:
the step throws `OperationCanceledException` with it as the inner exception and records nothing.
This has two limits. A real database error that the handler throws after the cancellation is not
counted either. SqlClient can also, rarely, report a cancelled command as an
`InvalidOperationException`, also inside EF's `DbUpdateException`; that is still recorded as a
failure. Any other exception stays a failure, also after the cancellation. An EF store of Gloaming
that the handler calls reports its own cancelled call as a cancellation. Once the handler has
returned or thrown, savepoint rollback, accounting and completion run with `CancellationToken.None`;
requested cancellation waits for these bounded writes instead of turning a known outcome into an
uncertain one. A transaction that cannot recover its savepoint is disposed without another
accounting write. Counts describe committed observations, not all handler entries/crashes. A cap
limits recorded failures across replicas/restarts, not every execution. Noncooperative handlers can
still hold locks/delay shutdown. Once a commit is attempted, a missing response is ambiguous. Never
infer rollback or issue a compensating failure write; fresh storage determines
completion/dead-letter state/eligibility.

A handler that returns normally has an outcome even when its token was cancelled: the step
completes the delivery with the handler's writes and returns `Processed`, on every database.
The rollback guard belongs to the EF base alone: `EfInboxHandler<TContext>` throws instead of
saving when the token is already cancelled as its derived `HandleAsync` returns, so its step
records nothing and the caller's rollback leaves the delivery claimable. A plain
`IInboxHandler<TStore>` that should not commit after cancellation throws itself.

## Supervision when accounting is unconfirmed

The optional inbox worker logs `InboxFailureAccountingException` as critical, rolls back its
transaction, waits its failure delay and polls again in a fresh scope; the
[worker contract](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract) states
the exact conditions. The rollback leaves the delivery uncharged and unlocked, so the next
attempt can select it and run its handler again. A lost connection heals this way: the server
rolls back the broken transaction, and the retry runs on a new connection. A persistently
broken accounting path does not: each attempt selects the delivery again, runs its handler
(unless its envelope is unreadable), fails to record the failure and logs once more, without
consuming the delivery's failure budget, until the dependency is repaired. Deliveries queued
behind it for the same subscription wait for that worker meanwhile; other workers in the host
keep running. Direct processor callers own equivalent
supervision. Alerting on the critical entry, readiness, deployment restart policy and process
exit status remain consumer responsibilities.

Repair the accounting dependency and inspect fresh storage; the worker resumes on its own. An
unrecorded failure leaves the last committed row state; a missing commit response can instead
leave committed retry/dead-letter state. Operator redrive applies only to an actually
dead-lettered row at its observed ReceiptId and revision. Supervision adds no lease, durable
started-at marker, consecutive-fault limit or global execution budget.

## Authorized redrive of retained work

```csharp
services.AddPostgresInboxDeadLetters<RenderDbContext>(RenderDbContext.Inbox);

// Authenticate/authorize first; select permitted subscription/producer in consumer code.
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var page = await deadLetters.ListAsync(transaction.GetDbTransaction(),
    "rendering.jobs", "exports", new(PageSize: 25), cancellationToken);
var item = await deadLetters.GetAsync(transaction.GetDbTransaction(),
    "rendering.jobs", "exports", messageId, cancellationToken);
if (item is not null)
    await deadLetters.RedriveAsync(transaction.GetDbTransaction(), "rendering.jobs", "exports",
        messageId, item.ReceiptId, item.Revision, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

An HTTP operator endpoint is consumer code. Here the authorization policy runs before the
endpoint resolves the store, and the request names the receipt and revision it observed:

```csharp
app.MapPost("/operations/inbox/{messageId:guid}/redrive", async (Guid messageId,
    Guid expectedReceiptId, long expectedRevision, RenderDbContext database,
    IInboxDeadLetters<RenderDbContext> deadLetters, CancellationToken cancellationToken) =>
{
    await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
    var result = await deadLetters.RedriveAsync(transaction.GetDbTransaction(), "rendering.jobs",
        "exports", messageId, expectedReceiptId, expectedRevision, cancellationToken);
    await transaction.CommitAsync(cancellationToken);
    return result == DeadLetterRedriveResult.Redriven ? Results.NoContent() : Results.Conflict();
}).RequireAuthorization("inbox-operator");
```

IInboxDeadLetters runs each operation as SQL on the caller's open transaction, and the caller
commits. Any transaction on the inbox's database works: a Dapper caller passes its own, and an
EF caller passes the one it began through its context, so the consumer's EF interceptor still
sets up transaction-start row security. The registered store is scoped and needs no handler,
worker or publisher. Resolving it grants no authority; consumer authorization, database grants
and row security, where the database has them, govern the row. EF query filters don't apply.
SELECT authority suffices for inspection; a redrive needs UPDATE grants. Authorize every invocation
and establish admitted tenant context/appropriate credentials before use.

ListAsync returns a detached `DeadLetterPage<InboxDeadLetter>` for one exact subscription/producer
lane, with an optional exact FailureCode. Page size, cursors, ordering and live-state paging follow
the [dead-letter query contract](outbox-recovery.md#dead-letter-queries); an inbox lane is one
subscription and producer. After a processed receipt
expires, a later dead letter under the same delivery key belongs to a new ReceiptId; consumers
distinguish that observed generation rather than treating MessageId as permanent receipt
evidence.

GetAsync returns metadata for a currently dead-lettered, unprocessed row, or null for missing,
invisible, pending, redriven or completed work. Results include identity, wire alias/version,
ReceiptId, revision, safe failure code, counts and lifecycle times. They exclude payload, tenant,
correlation/causation, tracing and exception text. Inspection takes no processing claim or
row lock; its observed revision can become stale immediately.

RedriveAsync requires both the observed ReceiptId and revision, so an old request cannot target a
later receipt generation even when revision values match. Redriven means a dead-lettered,
unprocessed row at that ReceiptId and revision became eligible at database now. It clears
dead-letter state, resets only the cycle count, increments revision/redrive count and records
last-redrive time. Receipt-generation failure history and last-failure diagnostics remain.
NotApplied means missing/invisible, not dead-lettered, completed or stale state. Empty message or
receipt IDs throw `ArgumentOutOfRangeException`; SQL faults and cancellation throw. The complete
envelope, delivery identity, schema, receipt and diagnostic fields remain unchanged.

The conditional UPDATE uses ordinary row locking. A qualifying locked row waits and rechecks
after the competing transaction. Requests for the same receipt generation/revision apply at most
once. Active work outside the dead-letter state is inapplicable and may return NotApplied
immediately; a redrive does not interrupt a processor. Stale requests cannot reopen a later
dead-letter state, including a new receipt under the same key after expiry. After response loss,
reuse the original ReceiptId/revision pair; obtaining new tokens requires a new consumer
operator-policy decision.

A later processor repeats current admission/decoding/business rules. Permanent conflicts can
be dead-lettered again. Equivalent intake still deduplicates dead-lettered, redriven and completed
rows; incompatible envelope reuse conflicts while the evidence remains. Separately authorized
[processed-receipt cleanup](inbox-retention.md) ends duplicate/content evidence and permits
new intake/execution. Operator identity, approval/audit records, logs and presentation remain
consumer policy. The store provides bounded metadata reads and one conditional redrive; it
provides no payload editor, discard or mark-processed operation.

## Schema and grants

The storage package's inbox DDL
([PostgreSQL](../Gloaming.Messaging.Postgres/README.md#tables),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#tables),
[SQLite](../Gloaming.Messaging.Sqlite/README.md#tables)) creates zero-default nonnegative
`revision`, `failure_count`, `failures_since_redrive` and `redrive_count` counts; nullable
`last_failed_at`, `dead_lettered_at` and `last_redriven_at` times; and a nullable
`last_failure_code` of at most 128 characters. Constraints enforce counts and consistent
metadata. The candidate index excludes dead letters, and a partial lookup index on
`(subscription_key, producer_key, dead_lettered_at, message_id)` covers unprocessed dead letters.
The nonnull, nonempty `receipt_id` is generated at intake. The Rendering, Inventory and Sales
migrations create this shape from the DDL. Native/bulk writes remain privileged.

Apply consumer-owned migrations before deploying the binary that uses them. Every processor,
operator and cleaner of one inbox runs the same Gloaming release; mixed releases and rollback
across a schema change are unsupported. Before 1.0, a release need not read rows that an earlier
release stored ([pre-1.0 versions](../../../docs/compatibility.md#pre-10-versions)).

On PostgreSQL, where the proofs establish these grants, restricted processors need SELECT plus
UPDATE of `processed_at`, `available_at`, `revision`, `failure_count`, `failures_since_redrive`,
`last_failed_at`, `last_failure_code`, `dead_lettered_at`. A redrive also needs UPDATE of
`redrive_count` and `last_redriven_at`. Column-restricted inspection/redrive roles also need
`receipt_id` SELECT; full inbox SELECT covers it, and it implies no INSERT, UPDATE or DELETE
authority. Intake needs INSERT, and SELECT on the table or on the thirteen columns it reads:
`subscription_key`, `producer_key`, `message_id`, `message_name`, `schema_version`, `payload`,
`tenant_key`, `correlation_id`, `causation_id`, `trace_parent`, `trace_state`, `failure_count` and
`failures_since_redrive`. It needs no sequence privilege: the column defaults generate identifiers
without one. Column grants cannot distinguish trusted processor SQL
from arbitrary SQL issued by the credential holder. Review application authority and row security
explicitly. Restricted roles need explicit grants; finite provisioning is not a role reconciler
and startup performs no DDL. The
[row security tests](../tests/MessagingInboxPostgres.IntegrationTests/RowSecurityTests.cs) run a
processor and an operator with these grants under a tenant policy.
