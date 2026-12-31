# Outbox recovery

This guide is for whoever decides what happens to a message that can't be published. It covers the failure
policy, what is counted, exceptions that leave an outcome open, inspecting, redriving and discarding dead
letters, and the database grants. [Dispatch](outbox.md#dispatch) describes an attempt.

- A failed publication is **retried** after a delay, without an end, unless a policy dead-letters it.
- A **dead letter** is never claimed again until an operator redrives it, and stays stored until an operator
  [discards](#operator-discard) it. Dead-lettering doesn't take back what a transport has already accepted,
  or stop a slow publisher that is still running.
- A stored row that no longer forms an envelope is dead-lettered at once.

## Consumer failure policy

```csharp
services.AddPostgresOutboxDispatcher<ExportDbContext, HttpExportPublisher>(
    ExportDbContext.Outbox,
    new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.FromSeconds(5) });
services.AddOutboxFailurePolicy<ExportDbContext, ExportFailurePolicy>();
```

Without a policy, a failed publication is retried after `RetryDelay`, with the code `publication-failed`, as
often as it fails.

A store has one policy, for all its routes. `Decide(OutboxFailure)` gets the message, the publisher's
exception and the failure counts, this failure included. After [the publication's
deadline](outbox.md#the-time-a-publication-has) a cancellation or a database error arrives as a
`TimeoutException`, with the publisher's exception inside. The policy returns
`FailureDecision.RetryAfter(delay, code)` or `FailureDecision.DeadLetter(code)`. This one, for an HTTP
publisher, stops at the third failure since the last redrive:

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

- Decide without I/O and without changing business state.
- Return a [valid code](../Gloaming.Messaging/README.md#failure-codes) and a nonnegative delay.
  When a policy throws or returns an invalid decision, the failure stays unrecorded, and the dispatch
  throws `OutboxOutcomeNotConfirmedException` with that message in `AccountingFailures`.
- A delay of zero makes the message eligible again at once, and under a hosted worker it can then [run
  without pause](../Gloaming.Messaging.Hosting/README.md#a-zero-retry-delay-runs-without-pause).

## What is counted

| Column | What it counts |
| --- | --- |
| `attempts` | Committed claims, also those that a crash or a cancellation ended |
| `failure_count` | Failures that were recorded, over the message's whole life |
| `failures_since_redrive` | Failures that were recorded since the last redrive |
| `redrive_count` | Redrives that were applied |
| `revision` | Every committed claim, completion, recorded failure and redrive |

A recorded failure raises both failure counts, stores the code and the time, ends the lease, and sets either
the time of the next attempt or the time of the dead letter, in one update.

**A limit on failures is not a limit on publications.** A crash, a lost claim and a publication that ends
because you cancelled it record no failure, and a failure whose recording could not be confirmed may or may
not have been counted. And a publisher's exception doesn't prove a refusal: a transport can accept a message
and lose the response.

What becomes of an attempt:

| An attempt | Recorded | Then |
| --- | --- | --- |
| You haven't cancelled, and the publisher throws, also because [its time](outbox.md#the-time-a-publication-has) ran out | A failure, as the policy decides | A retry after the delay, or a dead letter |
| The stored row doesn't form an envelope | A dead letter with the code `materialization-failed`; neither publisher nor policy is called | A redrive fails the same way until someone repairs the row |
| Another dispatcher has claimed the message | Nothing; it counts in `ClaimsLost`. After a failed publication the policy is asked, but its decision is dropped | The other claim decides |
| You cancel before the claim's commit | Nothing; the call throws `OperationCanceledException` | The message stays free to claim |
| You cancel during the claim's commit | The claim, and no failure; the publisher isn't called, and the call throws `OperationCanceledException` | The message is claimed again after the lease expires |
| You cancel, and the publisher throws an `OperationCanceledException`, or an exception that is or contains a `DbException` | Nothing; the call throws `OperationCanceledException` | The message is claimed again after the lease expires |
| You cancel, and the publisher returns | The completion; it counts in `Published` | Nothing more to do |
| You cancel, and the publisher throws another exception | A failure, as the policy decides; it counts in `FailuresRecorded` | A retry after the delay, or a dead letter |
| A telemetry listener throws as the publication starts | Nothing; the publisher isn't called, and the call throws the listener's exception | The message is claimed again after the lease expires |
| Your logger or a telemetry listener throws later, or for a row that doesn't form an envelope | The outcome, as in the other rows. The call then throws that exception, the first one of several, unless the outcome is [unconfirmed](#accounting-and-completion-faults-supervision) | As the recorded outcome says |
| The process dies | Every committed write remains | A leased row becomes eligible again at expiry |

The table holds for each message of a dispatch. When you cancel, the outcomes that are known are recorded.
Cancellation that prevents or interrupts a publication gives `OperationCanceledException` unless a write is
unconfirmed, or your logger or a telemetry listener threw. When every message has a known outcome,
cancellation alone doesn't keep the call from returning the counts.

With a [batch size](outbox.md#the-batch-size) above 1, a telemetry listener that throws as the batch span
starts, or as its size is measured, keeps all messages from the publisher: nothing is recorded, also for a
row that doesn't form an envelope, and the claims expire with their lease.

A claim that fails on the database is not a failure of the message and isn't counted as one. When its commit
isn't confirmed, the call throws `OutboxClaimNotConfirmedException`: nothing was published and nothing needs
repair. If the claim was written after all, `attempts` counts it and the message waits for its lease to
expire. `MessageIds` holds every message that the claim selected, in claim order, and is empty when it found
none. Wait and dispatch again.

**On SQLite, one unreadable message ID can stop the whole queue.** The ID is stored as text. When it can't
be read, every dispatch that reaches the row throws `InvalidDataException`, and the row keeps its place: a
dispatcher that claims its route publishes no message behind it, of any route, until someone repairs it. A
dispatch that reaches the row claims nothing, so the messages of its batch in front of it wait too. A
dispatcher that is [limited to other routes](outbox.md#dispatch-some-routes) goes on. Only other SQL can
leave such an ID, and the table's own checks refuse nearly every such write.

**After you have cancelled**, an exception of the publisher that is, or contains, a `DbException` also
counts as the cancellation, because a driver can report a cancelled statement as a failure ([the
rule](../../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors)). So a
real database error of the publisher isn't recorded then. Any other exception is recorded as a failure, also
the `InvalidOperationException` that SqlClient can, rarely, throw for a cancelled command. Once the
publisher has returned or thrown, your token no longer applies: completion and the recording of a failure
run to their end, each command within its command timeout.

## Accounting and completion faults, supervision

When the record of an outcome could not be confirmed, `DispatchAsync` throws one
`OutboxOutcomeNotConfirmedException` for the whole call. The write may have committed all the same. Nothing
tries it a second time, and if it didn't commit, the lease lasts until it expires. The exception names each
such message with an exception of its own:

| In the list | When | What it carries |
| --- | --- | --- |
| `AccountingFailures`: `OutboxFailureAccountingException` | The publication failed, and then the policy or the recording failed. A policy that throws gives this also when the claim was lost. Or the stored row doesn't form an envelope, and recording that failed: then nothing was published, `RetainedEnvelopeUnreadable` is true, and `PublicationFailure` is the error of reading the row | `MessageId`, `PublicationFailure` (also the inner exception) and `AccountingFailure`. `PublicationFailure` is the exception that the policy gets, so after [the deadline](outbox.md#the-time-a-publication-has) it can be a `TimeoutException` with the publisher's exception inside |
| `CompletionFailures`: `OutboxCompletionException` | The publisher returned, and recording the completion failed | `MessageId` and the inner exception. The policy isn't asked, and no failure is counted |

- `Confirmed` counts confirmed completions, recorded failures and lost claims.
- Each recording step commits its completions together, then its failures together. After
  cancellation or the publication deadline, the dispatcher records the remaining calls in a
  separate step when they all end. An error leaves earlier commits intact. A policy that throws
  leaves only its own message open.
- This exception takes precedence over cancellation and over an exception of your logger or of a
  telemetry listener. A message whose publication cancellation prevents or interrupts, or such a
  listener prevents, appears in neither list and contributes to none of the counts.

The [hosted worker](../Gloaming.Messaging.Hosting/README.md#execution-and-failure-contract) logs it as
critical and goes on. A loop of your own does the same: log the message IDs, wait, and dispatch again.
`OutboxClaimNotConfirmedException` is another case: [nothing was published](#what-is-counted), and nothing
needs repair.

Then repair what failed and read the row again:

- **Completed:** nothing to do. The write had committed.
- **Neither completed nor dead-lettered:** the message is published again, with the same ID. If its failure
  was recorded after all, the lease is gone and the retry delay counts; otherwise it waits for the lease to
  expire. No command is needed, and a redrive doesn't apply.
- **Dead-lettered:** a redrive starts it again, and a discard deletes it.

Don't write these columns yourself.

**While completion stays broken, messages can be published repeatedly.** Each attempt can leave
its accepted messages leased. As their leases expire, those messages can keep winning claims
ahead of later work. No failure count grows, so no policy stops it. Alert on the critical log
entry.

## Authorized inspection and redrive

```csharp
services.AddPostgresOutboxDeadLetters<ExportDbContext>(ExportDbContext.Outbox);

// Authorize the operator, and choose the route they may see, first.
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var page = await deadLetters.ListAsync(transaction.GetDbTransaction(),
    "exports.render", new() { PageSize = 25 }, cancellationToken);
var item = await deadLetters.GetAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, cancellationToken);
var result = await deadLetters.RedriveAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, observedRevision, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

`IOutboxDeadLetters<TStore>` needs no publisher or worker. Each operation runs on your transaction, which
you commit. **It checks no authority:** authorize every call, and set up the login or row-security context
that limits what it reaches. EF query filters don't apply to it.

An operator endpoint is your code. Here the authorization policy runs first, and a redrive that doesn't
apply is a conflict:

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

`ListAsync` and `GetAsync` return the dead letters of one exact route, without the payload, tenant,
correlation, trace context, exception text or lease token. `GetAsync` returns null for a message that is
missing, hidden from the login, of another route, or not a dead letter. Neither locks the row, so a revision
can be out of date at once.

### Dead-letter queries

These rules hold for the outbox and the inbox:

- `PageSize` is from 1 through 100, 50 by default. `FailureCode` filters on one exact
  [code](../Gloaming.Messaging/README.md#failure-codes).
- `After` takes the `NextCursor` of the page before. It belongs to one kind of store, table, route (or
  subscription and producer) and code filter; with any other, or when it is malformed, the call throws
  `ArgumentException` before it reads. The page size may change.
- The order is the time of the dead letter, then the message ID in the database's own order.
- A route, subscription or producer that isn't a [valid
  key](../Gloaming.Messaging/README.md#shared-storage-rules) throws `ArgumentException`. The stores write no
  row with such a key. If a table holds one, no operation here reaches it, except on SQL Server, where a key
  without the trailing space finds one that has it. Repair the row with SQL: a row with such a
  route or producer doesn't form an envelope, so a redrive alone only dead-letters it again.
- Pages show the live state, without a total. A redriven message disappears; one that is dead-lettered again
  can appear a second time; a continuation can return an empty page.
- A cursor is a position, not a permission. Authorize every page.

### Operator redrive

`RedriveAsync` applies only to a dead letter that still has the revision you pass. It makes the message
eligible at once, sets `failures_since_redrive` to zero, raises `revision` and `redrive_count`, and stores
the time in `last_redriven_at`. The message, its queued time, `attempts`, `failure_count` and the last
failure stay as they are. The next attempt runs the same publisher and policy, so a message whose cause
isn't repaired fails again.

`Redriven` means that the change is written in your transaction, and takes effect when you commit.
`NotApplied` means that nothing changed: the message is missing, hidden, of another route, waiting,
completed, or was changed since you read it. Of two redrives with the same revision, one applies.

When the response to your commit is lost, repeat the redrive with the same revision. If the first one had
committed, the repeat doesn't apply. Reading a new revision and redriving that is a new decision.

### Operator discard

```csharp
var result = await deadLetters.DiscardAsync(transaction.GetDbTransaction(),
    "exports.render", messageId, observedRevision, cancellationToken);
```

`DiscardAsync` deletes the row of a dead letter that nobody wants. It applies under the same condition as a
redrive: only to a dead letter that still has the revision you pass. `Discarded` means that the row is
deleted in your transaction, for good when you commit. `NotApplied` means that nothing changed, for the same
reasons as with a redrive. After a lost response to your commit, repeat the discard with the same revision.
One call discards one message, and nothing discards one unless you call it.

What a discard loses is what [retention](outbox-retention.md#what-is-lost-with-the-row) loses, and the
payload with it: the message ID can be enqueued again, so never reuse one. A discard takes back nothing that
a transport has already accepted. To keep a record of what was discarded and by whom, write it in the same
transaction when the result is `Discarded`.

## Schema, grants and deployment

The storage package's README has the table for
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md#tables), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md#tables) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md#tables). Apply the migration and the grants before you
deploy; no worker creates or changes a table. Run every dispatcher and operator of one outbox on the same
Gloaming release. Going back to an earlier release after its table has changed isn't supported.

On PostgreSQL, besides `USAGE` on the schema, a login needs on the outbox table:

| Login | Grants |
| --- | --- |
| A producer | `INSERT`. Enqueue reads nothing back |
| A dispatcher | `SELECT`, and `UPDATE` on `lease_token`, `lease_until`, `attempts`, `available_at`, `dispatched_at`, `revision`, `failure_count`, `failures_since_redrive`, `last_failed_at`, `last_failure_code` and `dead_lettered_at` |
| An operator who inspects | `SELECT` on the columns that a query returns or tests, without `payload` |
| An operator who redrives | The same, with `lease_token` and `lease_until`, and `UPDATE` on `dead_lettered_at`, `available_at`, `failures_since_redrive`, `revision`, `redrive_count` and `last_redriven_at` |
| An operator who discards | `DELETE` on the table, and `SELECT` on `route_key`, `message_id`, `revision`, `dispatched_at`, `dead_lettered_at`, `lease_token` and `lease_until`. No `UPDATE` |

`DELETE` covers the whole table, so a login that has it can delete waiting messages with SQL of its own; row
security can prevent that. Under row security a discard needs policies for `SELECT` and `DELETE` that admit
the row, and returns `NotApplied` without them. On SQL Server the login needs `SELECT` and `DELETE` on the
table; SQLite has no grants.

Column grants don't enforce the protocol: a login that may update `dead_lettered_at` can clear it with SQL
of its own. The library checks no grants, neither these nor those of `PUBLIC` or an inherited role.

[Backlog reads](outbox-observability.md) and [retention](outbox-retention.md) have their own.
