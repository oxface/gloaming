# Gloaming.Messaging.Hosting

Two hosted workers for Gloaming.Messaging: one dispatches a module's outbox, one processes a subscription of
its inbox. Each runs one attempt after another, in a fresh scope.

## When to use it

Your host runs dispatch or processing as an `IHostedService`. Only that host references this package. A
module that enqueues, handles or decides on failures doesn't, and neither does an application that calls
the dispatcher and the processor in a loop of its own.

## Install

```bash
dotnet add package Gloaming.Messaging.Hosting
```

It brings `Gloaming.Messaging`, and no storage package, EF Core or transport.

## Example

A host that dispatches the outbox of one store and processes one subscription of its inbox, on EF Core:

```csharp
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;

// Register the context, the dispatcher, the processor and the inbox handler as well.
services.AddEfOutboxConnectionSource<OrdersDbContext>();
services.AddEfInboxTransactionSource<OrdersDbContext>();

var polling = new WorkerPollingOptions
{
    IdleDelay = TimeSpan.FromMilliseconds(100), // the default
    FailureDelay = TimeSpan.FromSeconds(1), // the default
};
services.AddOutboxWorker<OrdersDbContext>(polling);
services.AddInboxWorker<OrdersDbContext>("orders.replies", polling);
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

Either worker works without the other. Each resolves these services in every attempt's scope, and once at
startup, where a missing one fails the host's start:

| Registration | Resolves for the store |
| --- | --- |
| `AddOutboxWorker<TStore>(options, batchSize)` | `IOutboxDispatcher<TStore>` and `IOutboxConnectionSource<TStore>` |
| `AddInboxWorker<TStore>(subscriptionKey, options)` | `IInboxProcessor<TStore>`, the subscription's keyed `IInboxHandler<TStore>` and `IInboxTransactionSource<TStore>` |

The storage package registers the dispatcher and the processor, and
[`AddInboxHandler`](../Gloaming.Messaging/README.md#registration) the handler. The two sources are yours, or
those of the EF adapter:

- `IOutboxConnectionSource<TStore>` returns an open connection with no transaction on it. Neither the worker
  nor the dispatcher closes it, so the disposal of the scope must, for example through a scoped context or a
  scoped connection.
- `IInboxTransactionSource<TStore>` begins one transaction on a connection that the scope owns, at an
  isolation level that the storage package accepts for processing
  ([PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation), [SQL
  Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation),
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions)). The worker runs the step once on it,
  commits with `CommitAsync` when the step returns, and disposes it either way, which must roll back a
  transaction that is not committed. It never runs the step or the commit a second time in an attempt.

An EF context with `EnableRetryOnFailure` fails every attempt of an EF inbox handler ([retrying execution
strategies](../Gloaming.Messaging.EntityFrameworkCore/README.md#retrying-execution-strategies)).

Each call adds a worker. A second call for the same store or subscription polls beside the first, so two
messages, or two deliveries of one subscription, can be handled at the same time. Nothing here limits
concurrency across workers or processes, or keeps an order.

The workers wait on the `TimeProvider` of the container, or on the system's when none is registered.
Register it as a singleton: with a scoped one the host doesn't start under scope validation, as in
Development, and otherwise keeps one instance for its whole life. A test clock registered there stops the
workers from polling until the test advances it.

The workers apply no migration and establish no tenant or user. Where a store needs such a context, its
source establishes it before the first statement.

### Dispatch in batches

`AddOutboxWorker` takes a batch size from 1, the default, through 1,000. Another value throws
`ArgumentOutOfRangeException` at registration.

```csharp
services.AddOutboxWorker<OrdersDbContext>(polling, batchSize: 100);
```

With a size of 1 each attempt calls `DispatchNextAsync`. With a larger one it calls `DispatchBatchAsync`,
which claims up to that many messages in one transaction and overlaps the calls to your publisher
([dispatch a batch](../docs/outbox.md#dispatch-a-batch)).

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

## Execution and failure contract

| An attempt | The next attempt starts |
| --- | --- |
| found nothing to do (`NoWork`, or a batch that claimed nothing) | after `IdleDelay` |
| returned a batch that published nothing and recorded a failure | after `FailureDelay` |
| returned anything else, `FailureRecorded` and `ClaimLost` of one message included | at once |
| threw, or its services could not be resolved or its scope disposed | after `FailureDelay` |

Both delays are positive and at most `int.MaxValue` milliseconds; another value throws
`ArgumentOutOfRangeException` at registration. They only pace the worker. When a failed message is tried
again is stored with the message.

### A zero retry delay runs without pause

After a recorded failure the worker doesn't wait, unless a whole batch published nothing, because the
message carries its own retry delay. With a delay of zero, from a failure policy or from the retry delay
that applies without one, the message is eligible again at once: it runs again, with one error log entry per
attempt, until a policy dead-letters it. Without a policy it never stops. Where a worker runs, use a positive
delay, or a policy that dead-letters after a bounded number of failures.

### A failed attempt doesn't stop the host

After startup, a worker logs every exception of an attempt, waits `FailureDelay` and tries again in a fresh
scope, without a limit on consecutive failures. So a database outage doesn't stop the host or its other
workers, and nothing but the log tells you: alert on it.

Neither does an exception of your logger. The worker gives it to the logger once, as an error, and goes on
after `FailureDelay`, whatever the logger does with it. It does so for each of a batch's two entries, so a
logger that throws at one still gets the other.

| What an attempt throws | Level | What it leaves |
| --- | --- | --- |
| `OutboxFailureAccountingException`, `OutboxCompletionException` | Critical | The outcome of a publication could not be confirmed as stored. The message keeps its lease until it expires and can then be published again, unless the write had committed after all. |
| `OutboxBatchNotConfirmedException` | Critical | The same for messages of a batch. One entry covers the unconfirmed completions and one the unconfirmed failure records, each with `MessageCount` and `MessageIds`. |
| `OutboxClaimNotConfirmedException` | Error | The commit of a claim could not be confirmed. Nothing was published. A claim that was written expires with its lease, and the message is then claimed again. The entry names the message as `MessageId`, or several with `MessageCount` and `MessageIds`. |
| `InboxFailureAccountingException` | Critical | The failure could not be recorded. The worker's transaction rolls back, so the delivery is not charged and its handler can run again. |
| Anything else, a failed connection or commit included | Error | A failed commit can still have stored the outcome, and a dispatcher can throw an exception of your logger or of a telemetry listener after it has stored it. Read the table again before you repair anything, and don't write failure columns yourself. |

None of them says that a receiver rejected the message. See [outbox](../docs/outbox-recovery.md) and
[inbox](../docs/inbox-recovery.md) recovery for the repair.

An entry about several messages has `MessageCount`, and `MessageIds` as one text with commas between the
first ten IDs, in the order of the exception. The exception that your own code catches holds them all. A
batch's entry carries the first failure of its group, not the `OutboxBatchNotConfirmedException`, whose text
has a line for each message. When the envelope of that first message is unreadable, the entry carries only
its accounting error.

The dispatcher and the processing step log the failures they return, so the worker logs only what they
throw. It logs a failed step before it disposes the transaction; a disposal that fails as well gets its own
entry. The entry of one failure carries the exception whole, except when `RetainedEnvelopeUnreadable` of an
accounting exception is true: the parsing error can quote a stored value, so the entry names only that
error's type and carries the accounting error. An exception of your publisher or handler is logged as it is,
whatever it quotes, and so is one of yours that wraps an accounting exception. Filtering those is the host's.
[A loop of your own logs thrown failures
itself](../Gloaming.Messaging/README.md#logging-a-thrown-failure).

Alert on the logger category, `Gloaming.Messaging.Hosting.OutboxWorker` or
`Gloaming.Messaging.Hosting.InboxWorker`, and the level. The event names and IDs are derived from the names
of internal log methods, so a release can change them.

### Shutdown

The worker passes the host's stopping token to the operation and starts no other attempt. Completion or
failure accounting that has begun still finishes. A message whose claim was committed, but whose publication
was cancelled or never began, stays leased: it is claimed again when `LeaseDuration` has passed, also by
another process.

After the stop, an `OperationCanceledException` of the attempt ends the worker without a log entry.
For any other exception it depends on who threw it:

- **Your connection or transaction source.** An exception with a `DbException` in its chain counts
  as the cancelled connect, because a driver can report it so, and is not logged. An outage of the
  database at that moment is then not logged either. Any other exception of the source is logged.
- **The dispatcher or the processing step.** Gloaming's own turn the cancelled statements and the
  cancelled publisher or handler into an `OperationCanceledException` themselves. Whatever else they
  throw is logged at the level in the table above, also with a `DbException` in it: a claim, an
  outcome or a failure may not be stored. A dispatcher or processor of your own has to do the same.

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
