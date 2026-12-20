# EF Core messaging adapter

The thin EF Core adapter for the storage-neutral roles in
[Gloaming.Messaging](../Gloaming.Messaging/README.md#role-contracts). References Gloaming.Messaging
and native EF Core Relational. No Npgsql, broker, Hosting, Events, EventSourcing, Persistence or
Tenancy dependency. Optional workers live in [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md),
which this package does not reference; its connection and transaction sources are what those
workers resolve for a context-backed store.

The adapter references no database provider. The shared
[storage behaviour suite](../tests/StorageBehaviour/StorageBehaviour.cs) runs through a context
on PostgreSQL ([outbox suite](../tests/MessagingOutboxPostgres.IntegrationTests/EfContextStorageTests.cs)),
SQL Server ([SQL Server suite](../tests/MessagingSqlServer.IntegrationTests/EfContextStorageTests.cs))
and SQLite ([EF suite](../tests/MessagingEntityFrameworkCoreSqlite.Tests/EfContextStorageTests.cs));
see [database support](../../../docs/compatibility.md#database-support).

## Transactions from the context

Enqueue, intake, the processing step and the dead-letter operations take the caller's
`DbTransaction`. An EF caller begins it through the context, so EF's transaction interceptors
run, and passes `GetDbTransaction()`, as the [enqueue example](../docs/outbox.md#enqueue) shows.

The outbox dispatcher begins its own transactions on an open connection.
`database.OpenDispatchConnectionAsync(cancellationToken)` opens the context's closed connection
through EF, so EF's connection interceptors, such as `UseRls` tenant setup under
`RlsScope.TransactionOrConnection`, run before the dispatcher sends anything. It requires a
closed connection and no context, enlisted or ambient transaction, and otherwise throws
`InvalidOperationException`. The connection stays open until the context closes it or is
disposed. The dispatcher begins its transactions on it with ADO.NET, so EF's transaction
interceptors don't run for them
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
resolve, for a store keyed by its context. Register them scoped. The connection source opens
the attempt scope's context connection with `OpenDispatchConnectionAsync` as above. The
transaction source begins a ReadCommitted transaction through the context, so EF's transaction
interceptors see the begin and the commit; its commit ignores cancellation, and
disposal without a commit rolls back. It throws `InvalidOperationException` when the context
already has a transaction.

```csharp
services.AddScoped<IOutboxConnectionSource<ExportDbContext>, EfOutboxConnectionSource<ExportDbContext>>();
services.AddScoped<IInboxTransactionSource<RenderDbContext>, EfInboxTransactionSource<RenderDbContext>>();
services.AddOutboxWorker<ExportDbContext>(polling);
services.AddInboxWorker<RenderDbContext>("rendering.jobs", polling);
```

Callable dispatch and processing require no worker or Hosting dependency. Hosts can supply their
own loop or select the [optional hosting package](../Gloaming.Messaging.Hosting/README.md)
for polling, fresh scopes, cancellation and supervision.

## EF inbox handlers

`EfInboxHandler<TContext>` is a base class for a handler whose local effects are tracked changes
on the processing context. It checks that the delivery's transaction is the context's current
transaction, calls the abstract `HandleAsync(message, transaction, cancellationToken)`, checks
that the handler kept that transaction, and then saves the context in it. A cancelled token
throws before the save and records no failure, so the caller's rollback leaves the delivery
claimable. The transaction argument serves an outbox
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
`InvalidOperationException`. No adoption with `UseTransaction` is needed, so EF's interceptors
keep running for the handler's writes.

## Messaging tables and EF mappings

Neither this adapter nor the storage packages
([PostgreSQL](../Gloaming.Messaging.Postgres/README.md),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md),
[SQLite](../Gloaming.Messaging.Sqlite/README.md)) provide inbox or outbox
EF mappings. The storage package binds each operation to a
`StorageTable(schema, name)` and publishes the tables' DDL, which a consumer copies into its own
migration, for example with `migrationBuilder.Sql(...)`. Enqueue, intake, processing, dispatch
and the dead-letter operations write and read the rows with SQL on the caller's connection, so
EF query filters, tenant ownership and save guards don't apply to them; database grants and
row-level security do, where the database has them. Expose the table identity where the
context's callers can reach it,
for example as a static property of the context:

```csharp
public sealed class ExportDbContext(DbContextOptions<ExportDbContext> options) : DbContext(options)
{
    public static StorageTable Outbox { get; } = new("exports", "outgoing_work");
}

services.AddPostgresOutbox<ExportDbContext>(ExportDbContext.Outbox);
```

A model that needs a row-security policy on one of these tables maps only the columns the
policy names, read-only and excluded from migrations, as the Sales
[reply lane](../../../samples/Wholesale/modules/Sales/Sales/SalesReservationReplyDatabase.cs) does.

Failure policies, dead letters, retention, backlog reads and observability work the same for EF
callers; the [family guides](../README.md#guides) state them. Domain eligibility,
whole-operation retry, tenant admission and deployment policy stay with the consumer, and every
save and commit stays with the caller, including the processing step's.
