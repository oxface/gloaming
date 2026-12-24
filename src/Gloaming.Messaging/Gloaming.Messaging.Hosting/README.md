# Optional messaging worker hosting

`Gloaming.Messaging.Hosting` provides explicitly selected sequential workers around the callable
roles in [Gloaming.Messaging](../Gloaming.Messaging/README.md#role-contracts). It depends on that
package and native DI, Hosting and Logging abstractions. It has no EF, provider, transport,
workflow, application-module or schema-discovery dependency. Only the host that runs a worker
references it: modules register their handlers and failure policies with
[Gloaming.Messaging](../Gloaming.Messaging/README.md#role-contracts), and enqueue-only
applications and callers supplying their own execution loop do not need it.

## Select a worker

Reference this package in the host and import its namespace. Each worker resolves one more
scoped service for its store from `Gloaming.Messaging`: the outbox worker an
`IOutboxConnectionSource<TStore>`, which opens the connection one dispatch attempt uses, and the
inbox worker an `IInboxTransactionSource<TStore>`, which begins the transaction one processing
step runs in. An EF consumer registers the sources of
[Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md#hosting-sources):

```csharp
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;

// Register the owning context, dispatcher/processor, handler and native logging first.
services.AddScoped<IOutboxConnectionSource<OrdersDbContext>, EfOutboxConnectionSource<OrdersDbContext>>();
services.AddScoped<IInboxTransactionSource<OrdersDbContext>, EfInboxTransactionSource<OrdersDbContext>>();
var polling = new WorkerPollingOptions(); // Waits 100 ms when idle, 1 s after a failed attempt.
services.AddOutboxWorker<OrdersDbContext>(polling);
services.AddInboxWorker<OrdersDbContext>("orders.replies", polling);
```

`AddOutboxWorker<TStore>(options)` opens one connection from the source per attempt and passes it
to the dispatcher. The source returns an open connection with no transaction on it. Neither the
worker nor the dispatcher closes that connection, so the scope's disposal must, for example
through the scoped EF context or a scoped connection.

`AddInboxWorker<TStore>(subscriptionKey, options)` begins one `IInboxTransaction` from the source
per attempt, runs the processing step once with its `Transaction`, commits it through
`CommitAsync` when the step returns and disposes it either way, which rolls back a transaction
the step threw in. The worker never runs the step or the commit a second time. A source without
EF begins the transaction on a connection its scope owns, ReadCommitted on PostgreSQL and SQL
Server; see [Gloaming.Messaging](../Gloaming.Messaging/README.md#role-contracts). An EF context with
`EnableRetryOnFailure` fails every attempt of an EF inbox handler; see
[retrying execution strategies](../Gloaming.Messaging.EntityFrameworkCore/README.md#retrying-execution-strategies).

The inbox worker resolves the subscription's keyed handler, which
[`AddInboxHandler<TStore,THandler>(subscriptionKey)`](../Gloaming.Messaging/README.md#role-contracts)
registers, and passes it to the processing step. The storage package's processor registration
resolves the store's one inbox failure policy, which branches on `InboxFailure.SubscriptionKey`
when the store has several subscriptions, and its dispatcher registration the outbox policy.

Both workers wait their polling delays on the `TimeProvider` registered in the container, or on
the system provider when none is, and the outbox dispatcher registrations read it for the
publication deadline. A worker is a singleton, so register `TimeProvider` as a singleton: with a
scoped one the host fails to start under scope validation, as in Development, and otherwise keeps
one instance for its whole life. A test clock registered there also stops the workers from polling
until the test advances it.

A second `AddOutboxWorker` or `AddInboxWorker` call for the same store adds a second worker, which
polls beside the first with its own options; two workers for one subscription process deliveries at
the same time.

Either worker can be selected independently. The host owns its `IHostedService` lifecycle
and `BackgroundServiceExceptionBehavior`. After startup these workers log and retry every failed
attempt, so a failure never stops the host: alert on their log entries (see the
[failure contract](#execution-and-failure-contract)). A hosted service of your own, such as a
transport intake loop, can still fault. On .NET 11, `StopHost` then stops the host and rethrows the
fault from `RunAsync`, `StopAsync` and `WaitForShutdownAsync`, so an unhandled fault ends the
process with a failure status. To choose the status instead, catch it in the host:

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

Resolve the workers before `RunAsync`, which disposes the host.

Registration supplies no context, provider, dispatcher, processor, logger, transport,
migration or trusted tenant/actor context. Missing required services fail startup. Context
establishment must satisfy the selected operation's own ordering rules; in particular, a
tenant-aware processor must establish context before beginning RLS work.

## Execution and failure contract

Each worker validates its bindings in a discarded startup scope, then invokes its callable
operation sequentially in a fresh async scope per attempt. Inbox startup also validates the
selected keyed handler and the transaction source, and outbox startup the connection source. The
scope is disposed before any polling delay. This adds no global
concurrency limit, ordering guarantee or workflow scheduler; multiple selected workers and
processes remain independent.

`IdleDelay` applies after `NoWork`; `FailureDelay` applies after an operation throws, which means
no durable outcome is known, and after the attempt's services cannot be resolved or its scope
cannot be disposed. Both must be positive and fit native `Task.Delay` bounds. Every
other result, including `FailureRecorded` and `ClaimLost`, immediately permits the next attempt:
a recorded failure already carries its own durable retry delay, so the worker neither logs it
again nor pauses the lane. A zero retry delay, from a failure policy or from the options'
`RetryDelay` when no policy is registered, therefore makes a failing message or delivery run again
without pause, with one error log entry per attempt, until a policy dead-letters it; without a
policy it never stops. Where a worker runs, use a positive delay or a policy that dead-letters
after a bounded number of attempts.
Storage, durable retry eligibility, leases and failure classification remain with the selected
callable operation, and the connection or transaction with the consumer's source; the polling
delay is not the durable retry schedule.

Every attempt exception is logged and retried in a fresh scope after `FailureDelay`, including a
lost connection during an attempt, in a scoped factory or in the scope's disposal, so a store's
outage does not stop the host or its other workers. A disposal that fails after the attempt is
logged on its own, as an error; the attempt's outcome stands. `OutboxFailureAccountingException`,
`OutboxCompletionException` and `InboxFailureAccountingException` are logged as critical with the
message's identity, because the operation could not confirm the failure it was recording or the
completion. The outbox message keeps its lease until it expires and can then publish again, unless
the unconfirmed write committed after all; the inbox delivery's accounting ran in the worker's
transaction, which rolls back, so the delivery stays uncharged and the next attempt can run its
handler again. Every other exception, including a connection or transaction failure before selection
and a failed commit after the step returned, is logged as an error. A failed commit may already have
persisted the step's outcome: inspect fresh storage and do not write compensating failure
metadata. None of these establishes that an external publisher rejected the message. There is
no consecutive-fault limit: while accounting or completion stays broken, the worker logs one
critical entry per attempt, `FailureDelay` apart, and alerting on it is the consumer's.
Requested shutdown ends the worker without a fault, after any completion or failure accounting
already under way. An `OperationCanceledException` once shutdown is requested ends the worker
without a log entry; any other exception an attempt throws during shutdown, the three above
included, is still logged. See [outbox recovery](../docs/outbox-recovery.md) and
[inbox recovery](../docs/inbox-recovery.md) for the callable guarantees and repair steps.

The dispatcher and the processing step log only the outcomes they return, so the worker logs what
they throw, once. The inbox worker does so before it disposes the transaction; a disposal that
throws as well replaces the exception and gets its own error entry. The worker's entry carries the
exception whole, with one case apart: when `RetainedEnvelopeUnreadable` of an accounting exception
is true, the parsing error can quote a stored value, so the entry names that error's type only and
carries the accounting error. A publisher's or handler's own exception is logged as it is, whatever
it quotes, and so is an exception of your own that wraps an accounting exception; filtering those
is the host's. A caller without these workers
[logs each thrown failure itself](../Gloaming.Messaging/README.md#logging-a-thrown-failure).

To filter or alert on the workers' entries, use the logger category
(`Gloaming.Messaging.Hosting.OutboxWorker` or `Gloaming.Messaging.Hosting.InboxWorker`), the level
and the event name: no explicit event ID is set, so .NET derives the name and the ID from the log
method's name, and renaming that method changes both. The names are not a contract: a release can
rename one. An alert on the category and `Critical` does not depend on them.

Cooperative cancellation reaches the operation and prevents subsequent attempts. A
non-cooperative publisher or handler can still hold shutdown; this package imposes no
deadline on arbitrary consumer code. Transport intake and delivery acknowledgments remain
consumer host responsibilities. See [process recovery](../docs/worker-recovery.md).

## Adoption and proofs

The worker and options types are in the `Gloaming.Messaging.Hosting` namespace, which native
logger categories follow.

Executable hosts include [the worker example](../samples/Delivery/README.md) and
[Wholesale](../../../samples/Wholesale/Worker/README.md). Provider/process tests exercise startup
validation, fresh scopes, cancellation and retry after a lost connection or a failed
resolution. Persistence-only adoption does not require Hosting abstractions.
