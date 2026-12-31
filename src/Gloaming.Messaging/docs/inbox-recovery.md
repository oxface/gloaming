# Inbox recovery

This guide is for whoever decides what happens to a delivery whose handler fails. It covers the failure
policy, what is stored after a failure, exceptions that leave it unrecorded, inspecting, redriving and
discarding dead letters, and the database grants. [Processing](inbox.md#separate-local-processing) describes
a step.

- A failed delivery is **retried** after a delay, without an end, unless a policy dead-letters it.
- A **dead letter** stays in the inbox table and is never selected again until an operator redrives it.
  Intake still recognizes a repeat of it, until an operator [discards](#discard-a-dead-letter) it.
- A stored row that no longer forms an envelope is dead-lettered at once.

## Consumer classification and stop policy

```csharp
services.AddPostgresInboxProcessor<RenderDbContext>(
    RenderDbContext.Inbox, retryDelay: TimeSpan.FromSeconds(1));
services.AddInboxFailurePolicy<RenderDbContext, RenderInboxFailurePolicy>();
```

Without a policy, a failed delivery is retried after `retryDelay`, with the code `processing-failed`, as
often as it fails. A failed save of an `EfInboxHandler` counts like a failure of the handler.

A store has one policy for all its subscriptions; `InboxFailure.SubscriptionKey` tells them apart.
`Decide(InboxFailure)` gets the message, the exception and the failure counts, this failure included. It
returns `FailureDecision.RetryAfter(delay, code)` or `FailureDecision.DeadLetter(code)`. The [policy of the
Delivery sample](../samples/Delivery/Rendering/RenderInboxFailurePolicy.cs) retries serialization failures
and deadlocks, and dead-letters at the third failure since the last redrive; the number, the delay and the
codes are the sample's own.

- Decide without I/O and without changing business state.
- Return a [valid code](../Gloaming.Messaging/README.md#failure-codes) and a delay that isn't negative. A
  policy that throws, or returns null or an invalid decision, makes the step throw
  `InboxFailureAccountingException`, and the failure isn't recorded.
- A delay of zero makes the delivery eligible again at once, and under a hosted worker it then [runs without
  pause](../Gloaming.Messaging.Hosting/README.md#a-zero-retry-delay-runs-without-pause).

## What commits after a failure

The step locks the delivery before it sets the savepoint. When the handler or the completion fails, it rolls
back to the savepoint, which removes every write that the handler made on the step's transaction, saved or
sent as SQL, new outbox messages included. A write that it committed on another connection stays. The lock
stays. In the same transaction it then records the failure, and counts it in `FailuresRecorded`. Your commit
stores it.

| Column | What it counts |
| --- | --- |
| `failure_count` | Failures that were recorded for this receipt |
| `failures_since_redrive` | Failures that were recorded since the last redrive |
| `redrive_count` | Redrives that were applied |
| `revision` | The completion, and every recorded failure and redrive |

A recorded failure raises both failure counts, stores the code and the time, and sets either the time of the
next attempt or the time of the dead letter. A later success keeps them. Dispose the scope after a failure:
its context still tracks the changes that were rolled back.

**A limit on failures is not a limit on executions.** What becomes of a step:

| A step | Recorded | Then |
| --- | --- | --- |
| The handler or the completion fails | A failure, as the policy decides | A retry after the delay, or a dead letter |
| The stored row doesn't form an envelope | A dead letter with the code `materialization-failed`; neither handler nor policy is called | A redrive fails the same way until someone repairs the row |
| You cancel, and the handler throws because of it | Nothing; the step throws `OperationCanceledException` | Roll back; the delivery is eligible again |
| The handler returns although you cancelled | The completion; the step counts it in `Processed` | Commit |
| The process dies or the connection is lost before your commit | Nothing | The database rolls back; the delivery is eligible again |
| Recording the failure fails | Nothing; the step throws `InboxFailureAccountingException` | [Below](#supervision-when-accounting-is-unconfirmed) |

A selection that fails on the database is not a failure of the delivery and isn't counted.

**On SQLite, one unreadable message ID can stop a whole subscription.** The IDs are stored as text. When the
message ID can't be read, every step that selects the row throws `InvalidDataException`, and the row keeps
its place: no delivery of the subscription behind it is processed, of any producer, until someone repairs
it. Other subscriptions go on. An unreadable receipt ID doesn't stop the step, which never reads it, but
`ListAsync` and `GetAsync` of the [dead letters](#authorized-redrive-of-retained-work) throw
`InvalidDataException` when they reach the row, and `ListAsync` does so for an unreadable message ID too.
Only other SQL can leave such an ID, and the table's own checks refuse nearly every such write.

**After you have cancelled**, an exception of the handler that is, or contains, a `DbException` also counts
as the cancellation, because a driver can report a cancelled statement as a failure ([the
rule](../../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors)). So a
real database error of the handler isn't recorded then. Any other exception is recorded as a failure, also
the `InvalidOperationException` that SqlClient can, rarely, throw for a cancelled command. Once the handler
has returned or thrown, your token no longer applies: the rollback to the savepoint, the completion and the
recording of a failure run to their end, each statement within its command timeout.

A plain handler that returns after a cancellation is completed. One that must not be throws itself, as
`EfInboxHandler<TContext>` does: it doesn't save when the token is cancelled as its `HandleAsync` returns.

## Supervision when accounting is unconfirmed

`InboxFailureAccountingException` says that a failure happened and could not be recorded: the rollback to
the savepoint failed, or the policy, or the write. It carries the subscription, producer and message ID,
`ProcessingFailure` (also the inner exception) and `AccountingFailure`. Roll the transaction back, as
disposal does. Nothing is counted, and the handler can run again. In a step of several deliveries the exception
names the one that failed, and the rollback takes back the outcomes of the others too.

The same exception comes when a stored row doesn't form an envelope and recording that failed. No handler
ran then, `RetainedEnvelopeUnreadable` is true, and `ProcessingFailure` is the error of reading the row.

A handler that ended the step's transaction causes it too, because the savepoint is gone. If the handler
returned, `ProcessingFailure` is the driver's error about the savepoint, `gloaming_inbox_work` for the first
delivery of a step and `gloaming_inbox_work_1` and so on for those after it, or an
`InvalidOperationException`; if it threw, its own exception. What it committed stays, and on SQLite a `COMMIT`
sent as SQL text can leave the delivery [processed all the
same](../Gloaming.Messaging.Sqlite/README.md#a-commit-sent-as-sql-text).

On SQL Server, a handler that began a transaction as SQL text and [left it
open](../Gloaming.Messaging.SqlServer/README.md#differences-from-postgresql) causes it as well. Nothing of the
step is stored.

So does a handler on SQL Server that [left a reader
open](../Gloaming.Messaging.SqlServer/README.md#processing-steps), because the rollback to the savepoint fails
beside it. With `MultipleActiveResultSets` that is so when the handler threw. When it returned, error 3981
comes as a `SqlException` instead, from the step's next savepoint or from your commit, if the reader is still
open there. With a batch size of 1 only the commit can fail so. Nothing is stored or counted then either, and
the handler runs again. The hosted worker logs this one [as an
error](../Gloaming.Messaging.Hosting/README.md#a-failed-attempt-doesnt-stop-the-host) and not as critical, so
alert on that entry too.

The [hosted worker](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract) rolls back, logs
it as critical, waits and tries again. A loop of your own does the same. After a lost connection the next
attempt simply works. While the cause lasts, each attempt can select the same delivery, run its handler and
fail again; no failure count grows, so no policy stops it, and that worker doesn't reach the deliveries
behind it. Alert on the critical log entry.

A failed commit of yours is another exception. Its outcome is open: read the row again. Don't write these
columns yourself.

## Authorized redrive of retained work

```csharp
services.AddPostgresInboxDeadLetters<RenderDbContext>(RenderDbContext.Inbox);

// Authorize the operator, and choose the subscription and producer they may see, first.
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var page = await deadLetters.ListAsync(transaction.GetDbTransaction(),
    "rendering.jobs", "exports", new() { PageSize = 25 }, cancellationToken);
var item = await deadLetters.GetAsync(transaction.GetDbTransaction(),
    "rendering.jobs", "exports", messageId, cancellationToken);
if (item is not null)
    await deadLetters.RedriveAsync(transaction.GetDbTransaction(), "rendering.jobs", "exports",
        messageId, item.ReceiptId, item.Revision, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`IInboxDeadLetters<TStore>` needs no handler or worker. Each operation runs on your transaction, which you
commit. **It checks no authority:** authorize every call, and set up the login or row-security context that
limits what it reaches. EF query filters don't apply to it.

An operator endpoint is your code. Here the authorization policy runs first, and the request names the
receipt and the revision that the operator saw:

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

`ListAsync` and `GetAsync` return the dead letters of one exact subscription and producer, without the
payload, tenant, correlation, trace context or exception text. `GetAsync` returns null for a delivery that
is missing, hidden from the login, or not a dead letter. Paging follows the [rules of the outbox's
queries](outbox-recovery.md#dead-letter-queries). Neither locks the row, so a revision can be out of date at
once.

`RedriveAsync` applies only to a dead letter that still has the receipt ID and the revision you pass. The
receipt ID keeps an old request from reaching a new receipt of the same message, stored after
[retention](inbox-retention.md) deleted the first. It makes the delivery eligible at once, sets
`failures_since_redrive` to zero, raises `revision` and `redrive_count`, and stores the time in
`last_redriven_at`. The message, the receipt ID, `failure_count` and the last failure stay as they are. The
next step runs the same handler and policy, so a delivery whose cause isn't repaired fails again.

`Redriven` means that the change is written in your transaction, and takes effect when you commit.
`NotApplied` means that nothing changed: the delivery is missing, hidden, waiting, processed, or was changed
since you read it. Of two redrives with the same receipt ID and revision, one applies. When the response to
your commit is lost, repeat the redrive with the same two values: if the first one had committed, the repeat
doesn't apply.

There is no operation that edits a payload or marks a delivery as processed. Recording who redrove what is
yours.

## Discard a dead letter

```csharp
var result = await deadLetters.DiscardAsync(transaction.GetDbTransaction(), "rendering.jobs", "exports",
    messageId, item.ReceiptId, item.Revision, cancellationToken);
```

`DiscardAsync` deletes the row of a dead letter that nobody wants. It applies under the same condition as a
redrive: only to a dead letter that still has the receipt ID and the revision you pass. `Discarded` means
that the row is deleted in your transaction, for good when you commit. `NotApplied` means that nothing
changed, for the same reasons as with a redrive. One call discards one delivery, and nothing discards one
unless you call it.

**After a discard, a redelivery of the message is queued again, and its handler can run again.** Intake
recognizes a repeat by the stored row, as [retention](inbox-retention.md#what-expiry-means) explains. So
discard a delivery when the transport no longer redelivers it, or when running its handler does no harm. The new
receipt has another receipt ID, so a repeated discard with the old one doesn't reach it. That also makes the
discard safe to repeat after a lost response to your commit.

The payload, the failure counts and the last failure are gone with the row. To keep a record of what was
discarded and by whom, write it in the same transaction when the result is `Discarded`.

## Schema and grants

The storage package's README has the table for
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md#tables), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md#tables) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md#tables). Apply the migration and the grants before you
deploy; no worker creates or changes a table. Run every processor, operator and retention job of one inbox
on the same Gloaming release. Going back to an earlier release after its table has changed isn't supported.

On PostgreSQL, besides `USAGE` on the schema, a login needs on the inbox table:

| Login | Grants |
| --- | --- |
| Intake | `INSERT`, and `SELECT` on `subscription_key`, `producer_key`, `message_id`, `message_name`, `schema_version`, `payload`, `tenant_key`, `correlation_id`, `causation_id`, `trace_parent`, `trace_state`, `failure_count` and `failures_since_redrive` |
| A processor | `SELECT`, and `UPDATE` on `processed_at`, `available_at`, `revision`, `failure_count`, `failures_since_redrive`, `last_failed_at`, `last_failure_code` and `dead_lettered_at` |
| An operator who inspects | `SELECT` on the columns that a query returns or tests, `receipt_id` included, without `payload` |
| An operator who redrives | The same, and `UPDATE` on `dead_lettered_at`, `available_at`, `failures_since_redrive`, `revision`, `redrive_count` and `last_redriven_at` |
| An operator who discards | `DELETE` on the table, and `SELECT` on `subscription_key`, `producer_key`, `message_id`, `receipt_id`, `revision`, `processed_at` and `dead_lettered_at`. No `UPDATE` |

`DELETE` covers the whole table, so a login that has it can delete waiting deliveries with SQL of its own;
row security can prevent that. Under row security a discard needs policies for `SELECT` and `DELETE` that
admit the row, and returns `NotApplied` without them. On SQL Server the login needs `SELECT` and `DELETE` on
the table; SQLite has no grants.

Column grants don't enforce the protocol: a login that may update these columns can do so with SQL of its
own. The library checks no grants.
