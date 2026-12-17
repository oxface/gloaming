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
run, and passes `GetDbTransaction()`:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
// Decide and change business state.
await outbox.EnqueueAsync(transaction.GetDbTransaction(), message, cancellationToken);
await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

Enqueue inserts the row at once, before the business save. Commit only when every write in the
transaction succeeded: a caller that catches a failed `SaveChanges` and commits anyway commits
the message.

The outbox dispatcher begins its own transactions on an open connection.
`database.OpenDispatchConnectionAsync(cancellationToken)` opens the context's closed connection
through EF, so EF's connection interceptors, such as a row-security lane's login check, run
before the dispatcher sends anything. It requires a closed connection and no context, enlisted or
ambient transaction, and otherwise throws `InvalidOperationException`. The connection stays open
until the context closes it or is disposed. The dispatcher begins its transactions on it with
ADO.NET, so EF's transaction interceptors don't run for them
([ADR 0050](../../../docs/adr/0050-messaging-storage-seam.md)).

```csharp
await using var scope = provider.CreateAsyncScope();
var database = scope.ServiceProvider.GetRequiredService<ExportDbContext>();
var dispatcher = scope.ServiceProvider.GetRequiredService<IOutboxDispatcher<ExportDbContext>>();
var result = await dispatcher.DispatchNextAsync(
    await database.OpenDispatchConnectionAsync(cancellationToken), cancellationToken);
```

`IOutboxDispatcher<TStore>` supplies one separately callable dispatch operation.
NoWork means no eligible row was claimed at that moment; Published means acceptance plus
guarded completion; FailureRecorded means a publication or rebuild failure was recorded under
the claim's fence; ClaimLost means the fence was lost first, and can follow successful
acceptance and permits later delivery. An exception means no durable outcome is known.

## Hosting delegate bodies

`EfMessaging.OpenDispatchConnectionAsync<TContext>` and
`EfMessaging.ProcessInTransactionAsync<TContext>` fit the delegates of the optional workers. The
first resolves the attempt scope's context and opens its connection as above. The second begins a
ReadCommitted transaction through the scope's context, runs the processing step with it and
commits when the step returns; an exception from the step disposes the transaction, which rolls
it back. The commit ignores the attempt's token, and a commit failure is not wrapped in
`InboxFailureAccountingException`. A lost commit response does not establish rollback. The body
throws `InvalidOperationException` when the context already has a transaction.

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
throws before the save, and the caller rolls back. The transaction argument serves an outbox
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

## Failure policies, dead letters and backlog

Optional IOutboxFailurePolicy selects delayed retry or dead-letter state after publication errors.
An unreadable retained envelope is dead-lettered under the same lease fence without calling the
publisher or its policy. Attempts counts committed claims; publisher failures do not prove
transport rejection. Independently registered IOutboxDeadLetters concentrates bounded metadata
List/Get and revision-conditional retry of the unchanged envelope. Unconfirmed failure
accounting and unconfirmed completion throw typed faults; see
[accounting and completion faults](../docs/outbox-recovery.md#accounting-and-completion-faults-supervision)
and [outbox recovery, authority and deployment](../docs/outbox-recovery.md).

OutboxBacklogSnapshot is detached aggregate metadata: pending/eligible/delayed/leased and
dead-letter counts, database observation time and nullable oldest eligible age. The
[PostgreSQL storage package](../Gloaming.Messaging.Postgres/README.md#dead-letters-retention-and-diagnostics)
supplies its callable read independently of dispatch/recovery. Health, sampling,
instrument names and alert thresholds stay consumer wiring; see
[outbox backlog](../docs/outbox-observability.md).

Inbox composition is independent: IInbox retains delivery in the caller's transaction, and
IInboxProcessor runs one processing step in a separate caller transaction.
Optional subscription-keyed IInboxFailurePolicy selects delayed retry or dead-letter state for
handler and completion failures using durable confirmed-failure counts; an envelope that
cannot be rebuilt is dead-lettered with `materialization-failed` without it. Independently registered IInboxDeadLetters supplies bounded
metadata list/detail and receipt-generation/revision-conditional retry; caller authorization
remains consumer wiring. ReceiptId distinguishes a retained receipt from later intake after
deletion; retry requires both ReceiptId and revision.
`AddInboxHandler<TStore,THandler>(subscriptionKey)` from the hosting package binds a
consumer-owned scoped handler through native keyed DI. The handler writes bounded local effects,
including optional outbox work, on the delivery's transaction. It does not commit or perform
external effects. There is no public lease or prepared-message handle.
An InboxFailureAccountingException retains delivery identity and both original errors when
failure accounting is unconfirmed. It faults the optional inbox worker without another poll;
native host supervision decides whether the host stops. The library installs no host-wide
setting. A recorded handler failure returns FailureRecorded; the worker polls again at once and
the recorded retry delay holds back that delivery, unless it is zero.

The PostgreSQL package separately supplies [finite processed-receipt cleanup](../docs/inbox-retention.md).
Only processed work qualifies. Deletion ends envelope/deduplication evidence and permits old
delivery to execute again; consumer semantic idempotency can outlive the receipt.

Keep domain eligibility, whole-operation retry, tenant admission and deployment policy with
the consumer. Every save and commit stays with the caller, including the processing step's.
See [inbox setup](../docs/inbox.md), [failure/recovery obligations](../docs/inbox-recovery.md)
and [complete obligations](../docs/capabilities.md).

See [durable message observability](../docs/observability.md) for optional W3C context and its columns, native
activity/meter names, failure logs and host-owned exporter configuration.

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
