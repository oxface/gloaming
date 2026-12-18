# EF Core messaging adapter

The thin EF Core adapter for the storage-neutral roles in
[Gloaming.Messaging](../Gloaming.Messaging/README.md#role-contracts). References Gloaming.Messaging
and native EF Core Relational. No Npgsql, broker, Hosting, Events, EventSourcing, Persistence or
Tenancy dependency. Optional workers live in [Gloaming.Messaging.Hosting](../Gloaming.Messaging.Hosting/README.md),
which this package does not reference; its `EfMessaging` members are ready-made bodies for the
workers' delegates.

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

## Hosting delegate bodies

`EfMessaging.OpenDispatchConnectionAsync<TContext>` and
`EfMessaging.ProcessInTransactionAsync<TContext>` fit the delegates of the optional workers. The
first resolves the attempt scope's context and opens its connection as above. The second begins a
ReadCommitted transaction through the scope's context, runs the processing step with it and
commits when the step returns, ignoring the attempt's token; an exception from the step disposes
the transaction, which rolls it back. The body throws `InvalidOperationException` when the
context already has a transaction.

```csharp
services.AddOutboxWorker<ExportDbContext>(
    polling, EfMessaging.OpenDispatchConnectionAsync<ExportDbContext>);
services.AddInboxWorker<RenderDbContext>(
    "rendering.jobs", polling, EfMessaging.ProcessInTransactionAsync<RenderDbContext>);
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
`ProcessInTransactionAsync`; a delivery on another transaction throws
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

## Provided-table mapping check

`ProvidedTable.RequireMapping<TRecord>` holds a context's mapping of a provided Messaging table
to what its `Configure*` method maps, whatever the EF provider. The due-intent and contribution
package (`Gloaming.Messaging.EntityFrameworkCore.Postgres`), the recurrence package and the
workflow package call it when they construct an operation; a package that provides its own
Messaging table calls it the same way. It applies the `Configure*` method to an empty model built
with the context's provider conventions and compares the context's design-time model with it,
once per model and without opening a connection. These must match:

- the table, schema and key;
- each property's column name, store type, length, precision, scale, Unicode and fixed-length
  facets, collation, default, computed SQL, value generation, save behavior, nullability and
  concurrency token, and the value converter's type and provider CLR type (its delegates are not
  compared, so a `Configure*` method that needs a particular conversion declares a converter type
  of its own, as `ConfigureWorkflows` does for the operation ledger);
- the foreign keys, exactly;
- each declared index's uniqueness, filter and columns, and each declared check constraint's
  SQL.

A context may add indexes, check constraints, annotations, grants and RLS policies. Extra or
shadow properties, added foreign keys, inheritance, owned, split, view or shared-table mappings
and any other change above fail with `InvalidOperationException`. Index names, key and
foreign-key constraint names, index methods and sort order, and column comments are not
compared. The comparison model does not apply the context's `ConfigureConventions`, so a
pre-convention setting that changes one of these columns, such as a default string length,
fails the same way.

The caller passes its `Configure*` method with the schema and table names the context maps,
and the tenant property it accepts tenant ownership of, if any; tenant ownership makes that
column required and a concurrency token. Query filters are not compared: each caller checks
them itself.

```csharp
ProvidedTable.RequireMapping<RecurringIntentRecord>(
    database,
    nameof(PostgresRecurrenceConfiguration.ConfigurePostgresRecurrence),
    model => model.ConfigurePostgresRecurrence(schema, table));
```

The check lives in this package rather than `Gloaming.EntityFrameworkCore` because it compares
relational table, column and constraint metadata, which needs EF Core Relational.
