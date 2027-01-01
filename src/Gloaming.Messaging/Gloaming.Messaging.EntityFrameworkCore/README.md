# Gloaming.Messaging.EntityFrameworkCore

The EF Core side of Gloaming.Messaging on every database: a dispatch connection opened through your
context, a base class for inbox handlers that save tracked changes, and the sources that let the workers
of Gloaming.Messaging.Hosting use your context.

## When to use it

Your application uses EF Core with one of the storage packages
([PostgreSQL](../Gloaming.Messaging.Postgres/README.md), [SQL Server](../Gloaming.Messaging.SqlServer/README.md),
[SQLite](../Gloaming.Messaging.Sqlite/README.md)), and it dispatches an outbox or handles an inbox through
a context. To enqueue only, you don't need this package: pass the transaction of your context to the store,
as the [enqueue example](../docs/outbox.md#enqueue) shows.

This package maps, creates and reads no table.

## Install

```bash
dotnet add package Gloaming.Messaging.EntityFrameworkCore
```

It brings `Gloaming.Messaging`, `Gloaming.EntityFrameworkCore` and EF Core Relational. It brings no
database provider, no storage package and no workers. It uses no save coordinator.

## Example

A host whose workers dispatch the outbox of one context and process the inbox of another. `polling` holds
the options of the [hosting package](../Gloaming.Messaging.Hosting/README.md):

```csharp
services.AddEfOutboxConnectionSource<ExportDbContext>();
services.AddEfInboxTransactionSource<RenderDbContext>();
services.AddOutboxWorker<ExportDbContext>(polling);
services.AddInboxWorker<RenderDbContext>("rendering.jobs", polling);
```

## Guides

- [The guides of the family](../README.md#guides): the outbox, the inbox, failure policies, dead letters,
  retention, backlog reads and observability. They are the same for EF callers.
- [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md): workers that poll. Dispatch and
  processing also run in a loop of your own.
- EF migrations for the tables, on
  [PostgreSQL](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md),
  [SQL Server](../Gloaming.Messaging.EntityFrameworkCore.SqlServer/README.md) and
  [SQLite](../Gloaming.Messaging.EntityFrameworkCore.Sqlite/README.md).
- [Database support](../../../docs/compatibility.md#database-support): what is tested on each database.

## Transactions from the context

Enqueue, intake, the processing step and the dead-letter operations take the caller's
`DbTransaction`. Begin it through the context, so that EF's transaction interceptors run, and pass
`GetDbTransaction()`. Inside an operation that already began one, pass
`database.Database.CurrentTransaction!.GetDbTransaction()`.

The outbox dispatcher begins its own transactions on an open connection.
`database.OpenDispatchConnectionAsync(cancellationToken)` opens the context's closed connection for it:

```csharp
await using var scope = provider.CreateAsyncScope();
var database = scope.ServiceProvider.GetRequiredService<ExportDbContext>();
var dispatcher = scope.ServiceProvider.GetRequiredService<IOutboxDispatcher<ExportDbContext>>();
var result = await dispatcher.DispatchAsync(
    await database.OpenDispatchConnectionAsync(cancellationToken), batchSize: 1, cancellationToken);
```

- It throws `InvalidOperationException` when the connection is not closed, as it is while the context has
  a transaction. The dispatcher refuses an ambient transaction.
- The connection stays open until the context closes it or is disposed.
- EF's connection interceptors run before the dispatcher sends anything, such as the tenant setup of
  `UseRls` under `RlsScope.TransactionOrConnection`. That setup needs a tenant: without one the open throws
  `TenantRequiredException`, and with one, tenant policies on the outbox table admit only that tenant's
  messages.
- EF's transaction interceptors don't run for the dispatcher's transactions, because it begins them with
  ADO.NET
  ([ADR 0050](../../../docs/adr/0050-messaging-storage-seam.md#transactions-and-connections-come-from-the-caller)).
  **On a `UseRls` context under the default `RlsScope.Transaction`, no tenant setup reaches the
  dispatcher**, so tenant policies on the outbox table hide every row and a dispatch claims nothing.
  Dispatch on a
  [tenantless lane](../../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#tenantless-lanes),
  or on a context without `UseRls` whose login the outbox policies admit to the rows it dispatches.

The [outbox guide](../docs/outbox.md#dispatch) states what the result counts.

## Hosting sources

The workers of the hosting package get their connections and transactions from an
`IOutboxConnectionSource<TStore>` and an `IInboxTransactionSource<TStore>`. For a store whose key is its
context, the two calls in the [example](#example) register them, scoped, and with the inbox source the [join
of a delivery's context](#joining-the-steps-transaction):

- `EfOutboxConnectionSource<TContext>` opens the context's connection with `OpenDispatchConnectionAsync`.
- `EfInboxTransactionSource<TContext>` begins a transaction through the context, so EF's transaction
  interceptors see the begin and the commit. The due-intent, recurring-intent and retention workers take their
  transactions from it too. It is ReadCommitted on PostgreSQL and SQL Server. On SQLite this source's
  transaction is Serializable and holds the write lock from its begin, so no other writer proceeds until it
  ends. The commit ignores cancellation, and disposal without a commit rolls back. The source throws
  `InvalidOperationException` when the context's connection is not closed, because an open one can have a
  transaction begun as SQL text that EF doesn't know.

A source of your own, with or without EF, is registered with
`AddScoped<IOutboxConnectionSource<TStore>, …>` or its inbox counterpart. The calls above keep a source or a
join that is registered already.

When the caller has cancelled and the call to EF fails, both sources and the join translate the failures that
[the rule for cancellations](../../Gloaming.EntityFrameworkCore/README.md#the-callers-cancellation-for-capability-authors)
lists: they throw `OperationCanceledException` with the caller's token, and the original exception is the
inner one. A worker that is stopped there ends without logging an error. The sources' own refusal is not
translated: a connection that is not closed gives `InvalidOperationException`, also with a cancelled token.

**A call that completes returns its result even when the token is cancelled by then.** Dispose a returned
inbox transaction. Leave the outbox connection open: it belongs to the scoped context, which closes it.

Two waits outlast the cancellation:

- On SQLite the transaction source waits for the write lock. When the
  [command timeout](../Gloaming.Messaging.Sqlite/README.md#how-long-a-call-waits-for-the-write-lock)
  passes, it throws. When the lock is released first, it returns the transaction, and the processing step
  throws.
- Npgsql waits until the connection timeout for a server that accepted the connection and doesn't answer.

## Joining the step's transaction

A worker with [a batch size above
1](../Gloaming.Messaging.Hosting/README.md#process-several-deliveries-in-one-step) gives each delivery a scope,
and so a context, of its own. The source's context began the step's transaction, so the delivery's has to
join it. `AddEfInboxTransactionSource<TContext>` registers `EfInboxTransactionJoin<TContext>` for that, which
puts the delivery's context on the step's connection and passes the transaction to EF's `UseTransactionAsync`.
Call it beside a source of your own too: it keeps your source and adds the join.

- **Pooled contexts are refused.** The pool would hand a context that is still on the step's connection to its
  next user. With `AddDbContextPool`, or a scoped context from a pooled factory, the join throws
  `InvalidOperationException`: the host doesn't start, and a join that you call yourself refuses the context
  too. Register the context with `AddDbContext` in the host that runs the worker.
- **EF's transaction interceptors see the begin and the commit on the step's context,** the one that the source
  used. On a delivery's context they see `TransactionUsed` instead. Work that an interceptor ties to the commit
  of the context that saved doesn't happen there.
- **The join refuses a context whose own connection is open,** unless it is the transaction's. It is open while
  the context has a transaction of its own. The join also refuses a transaction that has ended. An interceptor
  can refuse as well, as row security does for a transaction of another tenant. None of these is charged to the
  delivery.
- **The step's context doesn't see the rows that a delivery's context tracks,** and the other way round. Both
  read what the other wrote, because they share the transaction.

A join of your own implements `IInboxTransactionJoin<TStore>`, for example to initialize the tenant before it
calls this one ([under row
security](../Gloaming.Messaging.Postgres/README.md#process-several-deliveries-under-row-security)).

## EF inbox handlers

`EfInboxHandler<TContext>` is a base class for a handler whose local effects are tracked changes
on the processing context:

```csharp
public sealed class RenderExportHandler(RenderDbContext database)
    : EfInboxHandler<RenderDbContext>(database)
{
    protected override Task HandleAsync(
        IncomingMessage message, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var command = Decode(message); // your admission and decoding
        Database.Add(RenderJob.Create(command.ExportRequestId, command.PageCount));
        return Task.CompletedTask;
    }
}
```

It checks that the delivery's transaction is the context's own and still open, calls `HandleAsync`, checks
the same again, and then saves the context in that transaction. The commit stays with the caller. Use the
`transaction` argument for an outbox reply or other ADO.NET writes that commit with the delivery.

- **The context is in the transaction.** Begin the step's transaction through the handler's context, for
  example with `EfInboxTransactionSource<TContext>`, or [let that context
  join](#joining-the-steps-transaction), and register the context scoped. A delivery on another transaction
  throws `InvalidOperationException` before the handler runs, so nothing the handler would save is stored.
- **Several deliveries on one instance.** `ProcessAsync` gives every delivery of a step to the same handler.
  From its second call on, the base class clears the context's change tracker first, because a failed
  delivery's rows are rolled back and the context would still track them. What you tracked before the first
  call is saved with the first delivery; what you track between two steps that share the handler is dropped,
  so use a fresh scope for each step. Keep no entity from one delivery for the next.
- **EF's interceptors run for the handler's writes,** in a transaction that the context began and in one that
  it joined.
- **Cancellation.** When the token is cancelled as your `HandleAsync` returns, the handler throws
  `OperationCanceledException` and doesn't save. It also does so when your `HandleAsync` or the save
  ends, after the cancellation, with a cancellation of another token or with an exception that has a
  `DbException` in its chain, or the save with another `DbUpdateException` or an
  `InvalidOperationException`. That exception is then the inner one. The processing step records no
  failure, so the delivery can be claimed again after your rollback, which also undoes what the
  handler wrote in the transaction. Any other failure is thrown as it is and recorded. A save that
  completes counts, also when the token is cancelled by then.
- **A refusal or a database error after a cancellation.** When a save guard or an interceptor
  refuses the save with `InvalidOperationException` after the token was cancelled, the refusal is
  inside the cancellation, and the next attempt records it. An unrelated database error or a
  conflict is reported the same way, so read the inner exception before you repeat the call. Without
  a cancellation, a refusal is recorded at once.

## Retrying execution strategies

With `EnableRetryOnFailure` on the context, or an execution strategy of your own that retries, EF refuses a
query or save in a transaction that was not begun inside the strategy. Retries can also be on although your
code never asks for them: [turn them off](#turn-retries-off) there.

- **The inbox worker refuses such a context at startup.** `EfInboxTransactionSource<TContext>` throws
  `InvalidOperationException` from `VerifyInboxStep`, so the host doesn't start and no delivery is charged.
  Configure the context of the worker's store [without retries](#turn-retries-off), in the host that runs the
  worker. The worker tries a failed delivery again without them. It can't see what a handler runs, so it also
  refuses the context when the handler runs nothing that EF refuses: only ADO.NET commands on
  `InboxDelivery.Transaction`, a Gloaming workflow, or `Database.ExecuteSqlRawAsync`.
- **A transaction source of your own that wraps this one** implements `VerifyInboxStep` and calls this one's.
  Without that the worker starts, and EF's refusal counts against the delivery in every attempt.
- **In your own loop,** begin the transaction, run the step and commit inside
  `Database.CreateExecutionStrategy().ExecuteAsync(...)`, which repeats all three; use a fresh context for each
  repeat.
- **Dispatch and the due-intent, recurring-intent and retention workers work with either.** They run no query or
  save of the context in their transactions.

### Turn retries off

| The context is configured with | Without retries |
| --- | --- |
| `EnableRetryOnFailure()` | Remove the call |
| `ExecutionStrategy(...)` with a strategy of your own | Remove the call, or give a strategy whose `RetriesOnFailure` is false |
| `UseAzureSql(...)` of EF's SQL Server provider, which retries by default | `UseAzureSql(connectionString, options => options.EnableRetryOnFailure(0))` |
| `AddNpgsqlDbContext<TContext>(...)` or `EnrichNpgsqlDbContext<TContext>(...)` of Aspire's Npgsql integration, which retry by default | `DisableRetry = true` in the settings, as in `AddNpgsqlDbContext<TContext>("database", settings => settings.DisableRetry = true)`, or in the configuration section `Aspire:Npgsql:EntityFrameworkCore:PostgreSQL` |

Other integrations can do the same. `Database.CreateExecutionStrategy().RetriesOnFailure` of a context says
whether it retries.
