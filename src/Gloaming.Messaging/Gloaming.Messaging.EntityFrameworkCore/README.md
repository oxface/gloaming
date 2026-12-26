# EF Core messaging adapter

The thin EF Core adapter for the storage-neutral roles in
[Gloaming.Messaging](../Gloaming.Messaging/README.md#role-contracts). References Gloaming.Messaging,
Gloaming.EntityFrameworkCore for its check of the caller's transaction and its translation of a
cancellation, and native EF Core Relational. It uses no save coordinator. No Npgsql, broker, Hosting,
Events, EventSourcing or Tenancy dependency. Optional workers live in
[Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md), which this package does not
reference; its connection and transaction sources are what those workers resolve for a
context-backed store.

The adapter references no database provider. The shared storage behaviour suite's
[cases about what the caller brings](../tests/Behaviour/Storage/CallerBehaviour.cs), which are its
transaction, its dispatch connection and its business writes, run through a context,
as `EfContextStorageTests`, on PostgreSQL
([PostgreSQL suite](../tests/MessagingPostgres.Tests/Behaviour.cs)),
SQL Server ([SQL Server suite](../tests/MessagingSqlServer.IntegrationTests/Behaviour.cs))
and SQLite ([SQLite suite](../tests/MessagingSqlite.Tests/Behaviour.cs)).
On PostgreSQL and SQL Server its
[competing outbox cases](../tests/Behaviour/Storage/OutboxCompetitionBehaviour.cs) run through
contexts too, as `EfContextOutboxCompetitionTests`;
see [database support](../../../docs/compatibility.md#database-support).

## Transactions from the context

Enqueue, intake, the processing step and the dead-letter operations take the caller's
`DbTransaction`. An EF caller begins it through the context, so EF's transaction interceptors
run, and passes `GetDbTransaction()`, as the [enqueue example](../docs/outbox.md#enqueue) shows.

The outbox dispatcher begins its own transactions on an open connection.
`database.OpenDispatchConnectionAsync(cancellationToken)` opens the context's closed connection
through EF, so EF's connection interceptors, such as `UseRls` tenant setup under
`RlsScope.TransactionOrConnection`, run before the dispatcher sends anything. It throws
`InvalidOperationException` when the connection is not closed, as it is while the context has a
transaction; the dispatcher refuses an ambient transaction. The connection stays open until the
context closes it or is disposed. The dispatcher begins its transactions on it with ADO.NET, so
EF's transaction interceptors don't run for them
([ADR 0050](../../../docs/adr/0050-messaging-storage-seam.md)). On a `UseRls` context under the
default `RlsScope.Transaction` no tenant setup reaches the dispatcher, so tenant policies on the
outbox table hide every row and dispatch returns `NoWork`. Dispatch on a row-security lane, or
on a context without `UseRls` whose login the outbox policies authorize for its intended rows.

```csharp
await using var scope = provider.CreateAsyncScope();
var database = scope.ServiceProvider.GetRequiredService<ExportDbContext>();
var dispatcher = scope.ServiceProvider.GetRequiredService<IOutboxDispatcher<ExportDbContext>>();
var result = await dispatcher.DispatchNextAsync(
    await database.OpenDispatchConnectionAsync(cancellationToken), cancellationToken);
```

The [outbox guide](../docs/outbox.md#dispatch) states the dispatch results.

## Hosting sources

`EfOutboxConnectionSource<TContext>` and `EfInboxTransactionSource<TContext>` implement the
`IOutboxConnectionSource<TStore>` and `IInboxTransactionSource<TStore>` the optional workers
resolve, for a store keyed by its context. Register them scoped, as the two methods below do; the
long form, `AddScoped<IOutboxConnectionSource<TStore>, …>` and its inbox counterpart, remains for a
source of your own, with or without EF. The connection source opens the attempt scope's context
connection with `OpenDispatchConnectionAsync` as above. The transaction source begins a
ReadCommitted transaction through the context, so EF's transaction interceptors see the begin and
the commit; its commit ignores cancellation, and disposal without a commit rolls back. It throws
`InvalidOperationException` when the context's connection is not closed, as it is while the context
has a transaction, because an open one can have a transaction begun as SQL text that EF doesn't know.

When the caller cancels, both sources throw `OperationCanceledException` with the caller's token, on
every database, so a worker that is stopped there ends without logging an error. The exception of EF or
the driver, if there was one, is the inner exception. Two waits outlast the cancellation. On SQLite the
transaction waits for the write lock until the command timeout. Npgsql waits until the connection
timeout for a server that accepted the connection and doesn't answer.

```csharp
services.AddEfOutboxConnectionSource<ExportDbContext>();
services.AddEfInboxTransactionSource<RenderDbContext>();
services.AddOutboxWorker<ExportDbContext>(polling);
services.AddInboxWorker<RenderDbContext>("rendering.jobs", polling);
```

Callable dispatch and processing require no worker or Hosting dependency. Hosts can supply their
own loop or select the [optional hosting package](../Gloaming.Messaging.Hosting/README.md)
for polling, fresh scopes, cancellation and supervision.

## EF inbox handlers

`EfInboxHandler<TContext>` is a base class for a handler whose local effects are tracked changes
on the processing context. It checks that the delivery's transaction is the context's own and
still open, calls the abstract `HandleAsync(message, transaction, cancellationToken)`, applies the
same check again, and then saves the context in that transaction. A cancelled token throws before
the save and records no failure, so the caller's rollback leaves the delivery claimable. The
transaction argument serves an outbox
reply or other ADO.NET writes that commit with the delivery:

```csharp
public sealed class RenderExportHandler(RenderDbContext database)
    : EfInboxHandler<RenderDbContext>(database)
{
    protected override Task HandleAsync(
        IncomingMessage message, DbTransaction transaction, CancellationToken cancellationToken)
    {
        var command = Decode(message); // consumer admission and decoding
        Database.Add(RenderJob.Create(command.ExportRequestId, command.PageCount));
        return Task.CompletedTask;
    }
}
```

Begin the step's transaction through the same context, for example with
`EfInboxTransactionSource<TContext>`; a delivery on another transaction throws
`InvalidOperationException` before the handler runs, so nothing the handler would save is stored.
The step and the handler must therefore use one context instance: register the context scoped. No
adoption with `UseTransaction` is needed, so EF's interceptors keep running for the handler's writes.

## Retrying execution strategies

With `EnableRetryOnFailure` on the context, EF refuses a query or save in a transaction that was not
begun inside its execution strategy. The refusal is a handler failure like any other: under a
worker every attempt fails, and each one counts against the delivery. Register the context that a
worker processes with without a retrying strategy. In your own loop you can instead begin the
transaction, run the step and commit inside `Database.CreateExecutionStrategy().ExecuteAsync(...)`,
which repeats all three; use a fresh context for each repeat. Dispatch works with either.

## Tables

This package maps, creates and reads no table. The storage package owns the outbox and inbox DDL:
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md#tables),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#tables),
[SQLite](../Gloaming.Messaging.Sqlite/README.md#tables).

Failure policies, dead letters, retention, backlog reads and observability work the same for EF
callers; the [family guides](../README.md#guides) state them. Domain eligibility,
whole-operation retry, tenant admission and deployment policy stay with the consumer, and every
save and commit stays with the caller, including the processing step's.
