# Gloaming.Messaging.Hosting

Four hosted workers for Gloaming.Messaging: one dispatches a module's outbox, one processes a subscription of
its inbox, one releases its due intents, and one plans its recurring intents. Each runs one attempt after
another, in a fresh scope.

## When to use it

Your host runs dispatch, processing, the release of due intents or the planning of recurring ones as an
`IHostedService`. Only that host references this package. A module that enqueues, stages, handles or decides on
failures doesn't, and neither does an application that calls the dispatcher, the processor, the release and the
planning in a loop of its own.

## Install

```bash
dotnet add package Gloaming.Messaging.Hosting
```

It brings `Gloaming.Messaging`, and no storage package, EF Core or transport.

## Example

A host that dispatches the outbox of one store, processes one subscription of its inbox and releases the due
intents of one scope, on EF Core. [Planning recurring intents](#plan-recurring-intents) has an example of its own:

```csharp
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;

// Register the context, the dispatcher, the processor, the inbox handler and the due intents as well.
services.AddEfOutboxConnectionSource<OrdersDbContext>();
services.AddEfInboxTransactionSource<OrdersDbContext>();

var polling = new WorkerPollingOptions
{
    IdleDelay = TimeSpan.FromMilliseconds(100), // the default
    FailureDelay = TimeSpan.FromSeconds(1), // the default
};
services.AddOutboxWorker<OrdersDbContext>(polling);
services.AddInboxWorker<OrdersDbContext>("orders.replies", polling);

services.AddDueIntentScopes<OrdersDbContext>(["orders.reminders"]);
services.AddDueIntentWorker<OrdersDbContext>(polling);
```

## Guides

- [Process recovery](../docs/worker-recovery.md): what is safe when a process dies or shuts down.
- [Outbox recovery](../docs/outbox-recovery.md) and [inbox recovery](../docs/inbox-recovery.md): what each
  outcome means, failure policies and repair.
- [Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md#hosting-sources):
  the connection and transaction sources for a store with an EF context.
- Hosts that run the workers: the [Delivery sample](../samples/Delivery/README.md) and the [Wholesale
  worker](../../../samples/Wholesale/Worker/README.md).

## Select a worker

Each worker works without the others. It resolves these services in every attempt's scope, and once at
startup, where a missing one fails the host's start:

| Registration | Resolves for the store |
| --- | --- |
| `AddOutboxWorker<TStore>(options, batchSize)` | `IOutboxDispatcher<TStore>` and `IOutboxConnectionSource<TStore>` |
| `AddInboxWorker<TStore>(subscriptionKey, options, batchSize)` | `IInboxProcessor<TStore>`, the subscription's keyed `IInboxHandler<TStore>` and `IInboxTransactionSource<TStore>`. With a batch size above 1 [each delivery's scope](#process-several-deliveries-in-one-step) resolves the handler, and the store's `IInboxTransactionJoin<TStore>` if there is one |
| `AddDueIntentWorker<TStore>(options, batchSize)` | `IDueIntents<TStore>`, `IDueIntentScopeSource<TStore>` and `IInboxTransactionSource<TStore>` |
| `AddRecurringIntentWorker<TStore>(options, maxExamined)` | `IRecurringIntents<TStore>`, `IRecurringGenerationSource<TStore>` and `IInboxTransactionSource<TStore>` |

The storage package registers the dispatcher, the processor, the due intents and the recurring intents, and
[`AddInboxHandler`](../Gloaming.Messaging/README.md#registration) the handler. The source of the scopes is a
[fixed list or yours](#release-due-intents), and so is the [source of the
generations](#plan-recurring-intents). The other two sources are yours, or those of the EF adapter:

- `IOutboxConnectionSource<TStore>` returns an open connection with no transaction on it. Neither the worker
  nor the dispatcher closes it, so the disposal of the scope must, for example through a scoped context or a
  scoped connection.
- `IInboxTransactionSource<TStore>` begins one transaction on a connection that the scope owns, at an
  isolation level that the storage package accepts for processing, release and planning
  ([PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation), [SQL
  Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation),
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions)). The worker runs the step, the release or the
  planning once on it, commits with `CommitAsync` when that returns, and disposes it either way, which must
  roll back a transaction that is not committed. It never runs any of them a second time in an attempt. The
  inbox worker, the due-intent worker and the recurring-intent worker of one store share its source.

The inbox worker doesn't start with the EF adapter's transaction source over a context that has
`EnableRetryOnFailure`, or another strategy that retries, also when a provider or an integration turns that on
by default. [Turn it off](../Gloaming.Messaging.EntityFrameworkCore/README.md#turn-retries-off) for that
context; the other workers run with it ([retrying execution
strategies](../Gloaming.Messaging.EntityFrameworkCore/README.md#retrying-execution-strategies)). A transaction
source of your own can refuse the start of the inbox worker too, in its `VerifyInboxStep`.

Each call adds a worker. A second call for the same store or subscription polls beside the first, so two
messages, or two deliveries of one subscription, can be handled at the same time, and two batches of due
intents released. Two planners of one generation take turns. Nothing here limits concurrency across workers or
processes, or keeps an order.

The workers wait on the `TimeProvider` of the container, or on the system's when none is registered.
Register it as a singleton: with a scoped one the host doesn't start under scope validation, as in
Development, and otherwise keeps one instance for its whole life. A test clock registered there stops the
workers from polling until the test advances it.

The workers apply no migration and establish no tenant or user. Where a store needs such a context, its
source establishes it before the first statement, and its join does so for [each delivery's
scope](#process-several-deliveries-in-one-step).

### The batch size

`AddOutboxWorker` takes a batch size from 1, the default, through 1,000. Another value throws
`ArgumentOutOfRangeException` at registration.

```csharp
services.AddOutboxWorker<OrdersDbContext>(polling, batchSize: 100);
```

Each attempt calls `DispatchAsync` with that size, which claims up to that many messages in one transaction.
Above 1 the calls to your publisher overlap ([the batch size](../docs/outbox.md#the-batch-size)).

**Use a size above 1 only with a publisher that takes overlapping calls on one instance.** A publisher that
shares an EF context between calls, such as one over a scoped `DbContext`, stays at 1. Nothing checks this.

- **Choose a size that the broker accepts well within three quarters of the lease.** All messages of a batch
  share that time. Start at 100 or less, and lengthen the lease before you go higher.
- **More messages are leased at once.** `Leased` in the [backlog](../docs/outbox-observability.md) can reach
  the number of workers times the batch size, so set an alert on it accordingly.
- **A crash or a failed completion can repeat up to a batch of publications.**
- **A batch that published nothing and recorded a failure is followed by a pause** of `FailureDelay`. While a
  broker is down, a worker that went straight on would record failures across the backlog a batch at a time,
  and a policy that dead-letters after a few failures would empty the queue into the dead letters sooner. A
  batch that lost every claim isn't followed by a pause, because another dispatcher holds those messages.
  With a size of 1 the worker doesn't pause after a recorded failure.
  The pause also holds back a healthy route whose messages wait behind a batch's worth of failing ones, so
  give each route [a dispatcher of its own](../docs/outbox.md#dispatch-some-routes) when one can fail alone.

### Process several deliveries in one step

`AddInboxWorker` takes a batch size from 1, the default, through 100. Another value throws
`ArgumentOutOfRangeException` at registration.

```csharp
services.AddInboxWorker<OrdersDbContext>("orders.replies", polling, batchSize: 10);
```

Each attempt then processes up to that many deliveries in one transaction. The inbox guide says [what that
shares, what it costs and which size to start
with](../docs/inbox.md#process-several-deliveries-in-one-transaction). With a size of 1 the handler comes from
the attempt's scope. With a larger one:

- **Each delivery has a scope and a handler of its own.** The worker creates the scope, lets it join the
  step's transaction, resolves the handler, calls it and disposes the scope before the next delivery. So a
  handler can initialize a tenant or an actor for its delivery, and nothing that it keeps reaches another one.
- **A scoped EF context has to join the transaction,** because the step began it in another scope. The worker
  awaits the store's `IInboxTransactionJoin<TStore>` in each delivery's scope before it resolves the handler.
  `AddEfInboxTransactionSource` registers the [join of the EF
  adapter](../Gloaming.Messaging.EntityFrameworkCore/README.md#joining-the-steps-transaction), also beside a
  source of your own. Without a join an EF handler refuses every delivery, and each refusal is charged. A
  handler that writes only on `InboxDelivery.Transaction` needs none.
- **The EF adapter's join refuses a pooled context,** so the host doesn't start. Register the context with
  `AddDbContext` in this host, or stay at 1.
- **A scope that can't be set up is charged to no delivery.** When the join throws or the handler can't be
  resolved, the worker rolls the step back and logs the exception once, with the delivery's identity. No failure
  policy ends that: the delivery stays first in the queue, and the worker doesn't reach those behind it until the
  cause is gone. Refuse a message in the handler, not in a join of your own.
- **After a step that threw, the worker takes one delivery at a time.** It waits `FailureDelay` first, and
  returns to its batch size after as many steps with an outcome as that size. One delivery that makes its step
  throw each time then no longer takes the outcomes of those before it along. Another step that throws starts
  the count again. The delivery itself stays first in the queue. While it makes every step throw, the worker
  doesn't reach those behind it, [as with a size of
  1](../docs/inbox-recovery.md#supervision-when-accounting-is-unconfirmed), so alert on the log entry.
- **A step that processed nothing and recorded a failure is followed by a pause** of `FailureDelay`. While
  something is down that every handler needs, a worker that went straight on would record failures across the
  backlog a batch at a time.

An exception from the disposal of a delivery's scope changes no outcome, because the handler has ended by
then. The worker logs it, commits the step and waits `FailureDelay`.

### Release due intents

`AddDueIntentWorker` repeats the [release](../docs/due-intents.md#release) of a module's due intents into its
outbox. It publishes nothing: run an outbox worker for the same store, in this host or another.

Register the [scopes](../docs/due-intents.md#stage-and-suppress) that it releases, because nothing else tells
it which ones the module uses. **A scope that is not listed is never released.** A fixed list is enough when you
know them at startup:

```csharp
services.AddDueIntentScopes<OrdersDbContext>(["orders.reminders", "orders.renewals"]);
services.AddDueIntentWorker<OrdersDbContext>(polling, batchSize: 100); // 100 is the default
```

When they change while the host runs, register a source of your own in place of `AddDueIntentScopes`:

```csharp
services.AddScoped<IDueIntentScopeSource<OrdersDbContext>, ShopScopes>();

sealed class ShopScopes(OrdersDbContext database) : IDueIntentScopeSource<OrdersDbContext>
{
    public async Task<IReadOnlyList<string>> ListScopesAsync(CancellationToken cancellationToken) =>
        await database.Shops.Select(shop => shop.ScopeKey).ToListAsync(cancellationToken);
}
```

The worker lists the scopes at the start of each round, and then takes them in that order, each once however
often it is listed:

- **One attempt releases one batch of one scope, in a transaction of its own.** Nothing else runs in that
  transaction, as [recurrence](../docs/recurrence.md#transactions-and-storage) and [contribution
  sets](../docs/contributions.md#transactions-and-failures) ask. A scope with a large backlog gives the others
  their turn after each batch.
- **While a round releases anything, the next one follows at once.** A round that released nothing, or listed no
  scope, is followed by `IdleDelay`. Each round queries every listed scope, so choose a longer delay when there
  are many: a message then leaves up to that much later.
- **A batch that fails holds back no other scope.** The worker logs it, waits `FailureDelay`, goes on with the
  next scope and comes back to the failed one in the next round. Until you repair a scope that fails every time,
  as with [a message ID that is already in the outbox](../docs/due-intents.md#release), each round has that
  pause.
- **The batch size is at least 1,** and bounds the rows that one transaction locks. On SQL Server, [keep it at
  1,000 or less](../Gloaming.Messaging.SqlServer/README.md#due-intents).
- **What is due is decided by the host's clock,** the `TimeProvider` of the container, and not by the database's.
- **Several hosts can run the worker for one store.** No occurrence is released twice. On PostgreSQL and SQL
  Server they share the backlog. On SQLite they take turns, and all of them must run on [the one machine that
  has the database file](../Gloaming.Messaging.Sqlite/README.md#limits).

The worker stages, suppresses and plans nothing, and deletes no released occurrence.

### Plan recurring intents

`AddRecurringIntentWorker` repeats the [planning](../docs/recurrence.md#register-plan-and-release) of a module's
recurring intents. It only stages occurrences as due intents: run a [due-intent worker](#release-due-intents) for
their scopes and an outbox worker, in this host or another.

List the generations that it plans, each with the calendar and the policy that it was registered with. **A
generation that is not listed is never planned.** A fixed list is enough when you know them at startup:

```csharp
var rotation = new RecurringGeneration(
    new RecurringIntentKey("orders.rotation", scheduleId, generationId),
    new IntervalRecurrenceCalendar("rotation-v1", anchor, TimeSpan.FromHours(1)),
    MissedOccurrences.Coalesce,
    new RotationEnvelopes()); // your IRecurrenceEnvelopeFactory

services.AddRecurringGenerations<OrdersDbContext>([rotation]);
services.AddRecurringIntentWorker<OrdersDbContext>(
    new WorkerPollingOptions { IdleDelay = TimeSpan.FromSeconds(5) },
    maxExamined: 100); // the default
```

When they change while the host runs, register a source of your own in place of `AddRecurringGenerations`:

```csharp
services.AddScoped<IRecurringGenerationSource<OrdersDbContext>, ShopRotations>();

sealed class ShopRotations(OrdersDbContext database) : IRecurringGenerationSource<OrdersDbContext>
{
    public async Task<IReadOnlyList<RecurringGeneration>> ListGenerationsAsync(
        CancellationToken cancellationToken)
    {
        var shops = await database.Shops.Where(shop => shop.Rotates).ToListAsync(cancellationToken);
        return
        [
            .. shops.Select(shop => new RecurringGeneration(
                new RecurringIntentKey(shop.ScopeKey, shop.ScheduleId, shop.GenerationId),
                new IntervalRecurrenceCalendar("rotation-v1", shop.RotatesFrom, TimeSpan.FromHours(1)),
                MissedOccurrences.Coalesce,
                new RotationEnvelopes())),
        ];
    }
}
```

The worker lists the generations at the start of each round, and then takes them in that order, each key once
however often it is listed:

- **Register each generation yourself, before it is listed.** Your code calls `RegisterAsync` once, with the
  business change that starts the schedule. Planning a generation that isn't stored, or with another calendar or
  policy than the stored one, fails in every round.
- **One attempt plans one generation once, in a transaction of its own.** It releases nothing there, as
  [recurrence](../docs/recurrence.md#transactions-and-storage) asks. `maxExamined`, at least 1, bounds the passed
  occurrences that it steps through, so a generation with a large backlog gives the others their turn.
- **While a generation has more work, the next round follows at once.** A round after which none has any, or that
  listed none, is followed by `IdleDelay`.
- **Keep `IdleDelay` shorter than the shortest time between two occurrences of a schedule.** The worker stages
  the next occurrence once the one before it is due. One that passes before that is missed, and the [policy of its
  generation](../docs/recurrence.md#bounds-and-missed-occurrences) decides: `Skip` omits it. Each
  generation that fails adds a `FailureDelay` to the round, so count those pauses too.
- **Don't keep the default of 100 ms without a reason.** Each round locks and updates the row of every listed
  generation, also when it stages nothing. A few seconds serve most schedules, because the next occurrence is
  staged ahead of its time.
- **A generation that fails holds back no other one.** The worker logs it, waits `FailureDelay`, goes on with the
  next one and comes back to the failed one in the next round. Until you repair one that fails every time, each
  round has that pause.
- **The observed instant is the host's clock,** the `TimeProvider` of the container. Hosts whose clocks differ
  plan at the latest instant that the generation has seen.
- **Several hosts can run the worker for one store.** They take turns on a generation, and no occurrence is staged
  twice. On SQLite all of them must run on [the one machine that has the database
  file](../Gloaming.Messaging.Sqlite/README.md#limits).

To end a schedule, [stop the generation](../docs/recurrence.md#stop-and-replace) and drop it from the list. While
a stopped one is still listed, the worker plans nothing for it, but only with the calendar and the policy that it
was registered with: with others, its planning fails in every round. Dropping one without a stop leaves its
pending occurrence to be released.

## Execution and failure contract

| An attempt | The next attempt starts |
| --- | --- |
| found nothing to do; of a due-intent worker, the last one of a round that released nothing; of a recurring-intent worker, the last one of a round that left no generation with more work | after `IdleDelay` |
| published or processed nothing and recorded a failure, with a batch size above 1 | after `FailureDelay` |
| returned anything else, with a batch size of 1 a recorded failure too | at once |
| threw, or its services could not be resolved, or its scope or the scope of a delivery could not be disposed | after `FailureDelay` |

Both delays are positive and at most `int.MaxValue` milliseconds; another value throws
`ArgumentOutOfRangeException` at registration. They only pace the worker, which waits at least 1 millisecond,
also when a delay is shorter. When a failed message is tried again is stored with the message.

### A zero retry delay runs without pause

After a recorded failure the worker doesn't wait, because the message carries its own retry delay. Only a
worker with a batch size above 1 pauses, after an attempt that [published](#the-batch-size) or
[processed](#process-several-deliveries-in-one-step) nothing. With a delay of zero, from a failure policy or
from the retry delay that applies without one, the message is eligible again at once: it runs again, with one
error log entry per attempt, until a policy dead-letters it. Without a policy it never stops. Where a worker
runs, use a positive delay, or a policy that dead-letters after a bounded number of failures.

### A failed attempt doesn't stop the host

After startup, a worker logs every exception of an attempt, waits `FailureDelay` and tries again in a fresh
scope, without a limit on consecutive failures. So a database outage doesn't stop the host or its other
workers, and nothing but the log tells you: alert on it.

Neither does an exception of your logger. The worker gives it to the logger once, as an error, and goes on
after `FailureDelay`, whatever the logger does with it. It does so for each entry that an attempt can
have, so a logger that throws at one still gets the others.

| What an attempt throws | Level | What it leaves |
| --- | --- | --- |
| `OutboxOutcomeNotConfirmedException` | Critical | The outcome of a publication could not be confirmed as stored. The message keeps its lease until it expires and can then be published again, unless the write had committed after all. One entry covers the unconfirmed completions and one the unconfirmed failure records. Each names its message as `MessageId`, or several with `MessageCount` and `MessageIds`. |
| `OutboxClaimNotConfirmedException` | Error | The commit of a claim could not be confirmed. Nothing was published. A claim that was written expires with its lease, and the message is then claimed again. The entry names the message as `MessageId`, or several with `MessageCount` and `MessageIds`. |
| `InboxFailureAccountingException` | Critical | The failure could not be recorded. The worker's transaction rolls back, so the delivery is not charged and its handler can run again. |
| What the join or the resolution of the handler throws for a delivery, with a batch size above 1 | Error | Nothing was recorded for the delivery, and it holds back those behind it. The entry names it with `SubscriptionKey`, `ProducerKey` and `MessageId`, and carries the exception. |
| What a batch of due intents, or the listing of their scopes, throws | Error | The entry of a batch names its scope as `ScopeKey`. Its transaction rolls back, so its occurrences stay pending, unless the commit had succeeded after all. They are then in the outbox and not selected again. |
| What the planning of a generation, or the listing of the generations, throws | Error | The entry of a planning names its generation as `ScopeKey`, `ScheduleId` and `GenerationId`. Its transaction rolls back, so the next planning starts from the same progress, unless the commit had succeeded after all. It then continues from there and stages nothing twice. |
| Anything else, a failed connection or commit included | Error | A failed commit can still have stored the outcome, and a dispatcher can throw an exception of your logger or of a telemetry listener after it has stored it. Read the table again before you repair anything, and don't write failure columns yourself. |

None of them says that a receiver rejected the message. See [outbox](../docs/outbox-recovery.md) and
[inbox](../docs/inbox-recovery.md) recovery for the repair.

An entry about several messages has `MessageCount`, and `MessageIds` as one text with commas between the
first ten IDs, in the order of the exception. The exception that your own code catches holds them all. An
entry about unconfirmed outcomes carries the first failure of its group, not the
`OutboxOutcomeNotConfirmedException`, whose text has a line for each message. When the envelope of that
first message is unreadable, the entry carries only its accounting error.

The dispatcher and the processing step log the failures they return, so the worker logs only what they
throw. It logs a failed step before it disposes the transaction; a disposal that fails as well gets its own
entry. The entry of one failure carries the exception whole, except when `RetainedEnvelopeUnreadable` of an
accounting exception is true: the parsing error can quote a stored value, so the entry names only that
error's type and carries the accounting error. An exception of your publisher or handler is logged as it is,
whatever it quotes, and so is one of yours that wraps an accounting exception. Filtering those is the host's.
[A loop of your own logs thrown failures
itself](../Gloaming.Messaging/README.md#logging-a-thrown-failure).

Alert on the logger category, `Gloaming.Messaging.Hosting.OutboxWorker`,
`Gloaming.Messaging.Hosting.InboxWorker`, `Gloaming.Messaging.Hosting.DueIntentWorker` or
`Gloaming.Messaging.Hosting.RecurringIntentWorker`, and the level. The event names and IDs are derived from
the names of internal log methods, so a release can change them.

### Shutdown

The worker passes the host's stopping token to the operation and starts no other attempt. Completion or
failure accounting that has begun still finishes. A message whose claim was committed, but whose publication
was cancelled or never began, stays leased: it is claimed again when `LeaseDuration` has passed, also by
another process.

After the stop, an `OperationCanceledException` of the attempt ends the worker without a log entry.
For any other exception it depends on who threw it:

- **Your source of connections, transactions, scopes or generations, or your join.** An exception with a
  `DbException` in its chain counts as the cancelled call, because a driver can report it so, and is not
  logged. An outage of the database at that moment is then not logged either. Any other exception of the
  source or join is logged.
- **The dispatcher, the processing step, the release or the planning.** Gloaming's own turn the cancelled
  statements and the cancelled publisher or handler into an `OperationCanceledException` themselves. Whatever
  else they throw is logged at the level in the table above, also with a `DbException` in it: a claim, an
  outcome or a failure may not be stored. An implementation of your own has to do the same.

The worker doesn't undo what the attempt did: a message can have been published. A publisher or
handler that ignores its token holds the shutdown, because this package sets no deadline of its own.

### Other hosted services

A hosted service of your own, such as a transport's intake loop, can still fault. With
`BackgroundServiceExceptionBehavior.StopHost`, .NET 11 stops the host and rethrows the fault from
`RunAsync`, `StopAsync` and `WaitForShutdownAsync`, so the process ends with a failure status unless you
catch it. To choose the status, catch it in the host:

```csharp
using var host = builder.Build();
BackgroundService[] workers = [.. host.Services.GetServices<IHostedService>().OfType<BackgroundService>()];
try
{
    await host.RunAsync();
}
catch (Exception) when (workers.Any(worker => worker.ExecuteTask is { IsFaulted: true }))
{
    Environment.ExitCode = 1;
}
```

Resolve the services before `RunAsync`, which disposes the host.
