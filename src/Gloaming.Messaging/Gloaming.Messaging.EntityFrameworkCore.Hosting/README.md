# Optional EF messaging worker hosting

`Gloaming.Messaging.EntityFrameworkCore.Hosting` provides explicitly selected sequential
workers around the callable roles in
[Gloaming.Messaging.EntityFrameworkCore](../Gloaming.Messaging.EntityFrameworkCore/README.md).
It depends on that package and native EF Core, DI, Hosting and Logging abstractions. It
has no provider, transport, workflow, application-module or schema-discovery dependency.
Enqueue-only applications and callers supplying their own execution loop do not need it.

## Select a worker

Reference this package in the host and import its namespace:

```csharp
using Gloaming.Messaging.EntityFrameworkCore.Hosting;

// Register the owning context, dispatcher/processor, handler and native logging first.
var polling = new WorkerPollingOptions(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
services.AddOutboxWorker<OrdersDbContext>(polling);
services.AddInboxWorker<OrdersDbContext>("orders.replies", polling);
```

Either worker can be selected independently. The host owns its `IHostedService` lifecycle
and `BackgroundServiceExceptionBehavior`; use native host supervision for fatal faults.
On .NET 11, `StopHost` stops the host after a worker fault and then rethrows the fault from
`RunAsync`, `StopAsync` and `WaitForShutdownAsync`, so an unhandled fault ends the process
with a failure status. To choose the status instead, catch it in the host:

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

Registration supplies no context, provider, dispatcher, processor, handler, logger, transport,
transaction, migration or trusted tenant/actor context. Missing required services fail
startup. Context establishment must satisfy the selected operation's own ordering rules;
in particular, a tenant-aware processor must establish context before beginning RLS work.

## Execution and failure contract

Each worker validates its bindings in a discarded startup scope, then invokes its callable
operation sequentially in a fresh async scope per attempt. Inbox startup also validates the
selected keyed handler. The scope is disposed before any polling delay. This adds no global
concurrency limit, ordering guarantee or workflow scheduler; multiple selected workers and
processes remain independent.

`IdleDelay` applies after `NoWork`; `FailureDelay` applies after an operation throws, which means
no durable outcome is known. Both must be positive and fit native `Task.Delay` bounds. Every
other result, including `FailureRecorded`, immediately permits the next attempt: a recorded
failure already carries its own durable retry delay, so the worker neither logs it again nor
pauses the lane. Dependency/model/provider failures during resolution escape the loop.
Storage, durable retry eligibility, leases, transactions and failure classification remain
with the selected callable operation; the polling delay is not its durable retry schedule.

Unconfirmed outbox failure accounting or completion faults the outbox worker without another
poll. Unconfirmed inbox failure accounting similarly faults the inbox worker. The worker
logs its supervision diagnostic and lets the native host apply the selected fault policy.
Requested shutdown ends the worker normally, after any completion or failure accounting already
under way. A recorded failure is a result that the operation has already logged, so the worker
polls again at once. An exception from an attempt means no durable outcome is known: the worker
logs it and retries in a new scope after `FailureDelay`; it never establishes that an external
publisher rejected the message. See
[outbox recovery](../docs/outbox-recovery.md) and
[inbox recovery](../docs/inbox-recovery.md) for the callable guarantees.

Cooperative cancellation reaches the operation and prevents subsequent attempts. A
non-cooperative publisher or handler can still hold shutdown; this package imposes no
deadline on arbitrary consumer code. Transport intake and delivery acknowledgments remain
consumer host responsibilities. See [process recovery](../docs/worker-recovery.md).

## Adoption and proofs

The worker, options and registration types are in the
`Gloaming.Messaging.EntityFrameworkCore.Hosting` namespace, which native logger categories follow.

Executable hosts include [the worker example](../samples/Delivery/README.md) and
[Wholesale](../../../samples/Wholesale/Worker/README.md). Provider/process tests exercise startup
validation, fresh scopes, cancellation and fatal supervision. Persistence-only adoption does
not require Hosting abstractions.
