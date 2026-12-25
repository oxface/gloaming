# Gloaming.EntityFrameworkCore

The save coordinator, through which Gloaming's save capabilities guard a context's saves.
Dependencies are EF Core and DI Abstractions; this package depends on no feature family or provider.

The family has a second package,
[`Gloaming.EntityFrameworkCore.Sqlite`](Gloaming.EntityFrameworkCore.Sqlite/README.md), which holds
`UseSqliteStrictTables()` for the SQLite mappings of Gloaming's tables. The rest of this page is
about `Gloaming.EntityFrameworkCore`.

The save coordinator is Gloaming's installed integration with the consumer's `SaveChanges`: one
native EF interceptor per context. Registering a save capability for a context installs it on the
options that EF's dependency injection builds for that context. It discovers nothing: it runs only
the capabilities the context's current model declares, through the registrations the consumer added
for that context. Where it is installed, it fails closed: a save on a context whose current model
declares a capability with no registration throws before any Gloaming capability runs, and names the
registration to add. The context's own `SaveChanges` override runs before the interceptor, and
[some saves run no guard](#saves-that-no-guard-checks). A capability's save guard has no other public entry
point. The Messaging outbox and inbox and command receipts have no save guard: they write their
rows with SQL on the caller's transaction.

The independent [coordinator contract suite](tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj) uses
only this library, native EF/Npgsql and DI, with no database connection or sample dependency:

```sh
dotnet test --project src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj
```

The [database behaviour suite](tests/TestSupport) runs the coordinator and the check of the
caller's transaction on a real PostgreSQL, SQL Server and SQLite database; the
[database support table](../../docs/compatibility.md#database-support) states what it proves and
each database's limits.

[Wholesale reaction tests](../../samples/Wholesale/IntegrationTests/Reactions/ReactionTests.Faults.cs)
separately prove real PostgreSQL saving and rollback with ownership and outbox roles. The [test guide](../../tests/README.md)
distinguishes library contracts, adopter wiring and Wholesale business assertions.

## Module composition

```csharp
services.AddDbContext<OrdersContext>(options => options.UseNpgsql(connection));
services.AddTenantOwnershipValidation<OrdersContext>();
services.AddEventReactions<OrdersContext, OrdersModule>(events =>
    events.AddReaction<OrderSubmitted, ReserveAllowance>());
```

Each registration installs the save coordinator through EF's `ConfigureDbContext`, for
`AddDbContext`, `AddDbContextFactory` and their pooled forms. Repeated installation is idempotent.
EF applies a context's configurations in registration order, so the save coordinator runs among the
context's interceptors where its first capability registration stands. Register the capabilities
after `AddDbContext` if your own interceptors add or edit rows. Registered before it, the guards
check the rows first: a row that an interceptor then adds or edits is saved unchecked, and a row
that an interceptor would have completed, for example by setting its owner, is refused. A later
`ConfigureGloamingCapabilities` call doesn't move the save coordinator.

Feature packages supply the helpers above. Their model helpers declare requirements per context:
HasTenantOwnership and ConfigureEventReactions in this example. Cached model
annotations contain stable keys, never scoped services. Runtime bindings are typed by context.
Another context's registration cannot enable a capability here. Storage declarations do not start
workers or invent integration-message mappings.

The save coordinator keeps each context lease's operation apart, so contexts can share its options:
`AddDbContextFactory`, `AddPooledDbContextFactory` and context pooling serve all their contexts
from one installation, and a pooled instance starts each lease with a new operation.

The save coordinator resolves the registered capabilities from the provider the options were built
with, once per model, and keeps them for the contexts built from those options. Under scoped
`AddDbContext` that is the operation's provider. A pool or a singleton factory gives the root
provider, which suits only singleton capabilities. Event reactions and the PostgreSQL tenant
row-security capability are scoped, so their contexts use scoped `AddDbContext`. Under a pool or a
singleton factory, such a context fails with `Cannot resolve scoped service … from root provider.`
only when DI scope validation is on. .NET hosts turn it on by default only in Development; without
it the capability works on the root scope's services, not the operation's, and event reactions
[refuse the save](../Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#registration-and-sources).

Options that EF's dependency injection doesn't build need the explicit call. A context built without
DI installs the save coordinator from `OnConfiguring`, with a provider that holds its registrations:

```csharp
public sealed class LedgerContext(DbContextOptions<LedgerContext> options) : DbContext(options)
{
    // The guards are singletons, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddAuditValidation<LedgerContext>()
        .BuildServiceProvider();

    // OnConfiguring runs for each instance, on options built from the ones passed in.
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.ConfigureGloamingCapabilities<LedgerContext>(Capabilities);
}
```

### Saves that no guard checks

These mistakes report nothing, and the save succeeds unchecked:

- Options built by hand, without `ConfigureGloamingCapabilities<TContext>(provider)`, have no save
  coordinator, even when the container holds the registrations.
- A context with no capability registered has no save coordinator, so nothing reports the
  registrations its model declares. Once one is registered, a save fails on the first missing one
  and names it.
- A registration whose type argument isn't the context type that EF builds, such as its base class,
  installs nothing on that context.
- Where the context's first capability registration stands before the call that adds one of your
  interceptors, the guards run before that interceptor, and a row it adds or edits is saved
  unchecked.

## Execution and extension

Both native sync and async paths run selected Prepare bindings, then selected Validate bindings.
Registration order is preserved within each phase. Validators therefore see handler-created work
even when registered first, and inspect the proposal rather than change it. An async save calls
`RunAsync`, whose default implementation calls `Run`; a capability that reads the database or
prepares asynchronously implements it. Domain handlers lacking sync support reject sync saves.

When the plan has a Validate binding and automatic change detection is on, the save coordinator
runs one full change-detection pass before the validators and suspends automatic detection while
they run, so a validator's `Entries()` call doesn't scan the tracker again; EF's own detection
still runs after the save coordinator. That pass is the only one the save coordinator adds, and a
plan with Prepare bindings only adds none. Prepare bindings run with automatic detection as the
consumer set it, so one that reads `Entries()` still scans when it is on.

With automatic detection off, the save coordinator detects nothing, as native EF doesn't:
bindings and the save see only the states the tracker already holds. An undetected edit to an
`Unchanged` entry is neither validated nor saved; `Added` entries and properties already marked
modified are checked and written with their current values. Call `ChangeTracker.DetectChanges()`
before saving, as native EF requires; a reaction handler that edits tracked entities directly does
the same. With it off, Gloaming's own staging operations detect only the rows they change
(`Entry(row).DetectChanges()`), and Gloaming's guards detect nothing.

Feature authors declare RequireGloamingCapability(key, registration) during model construction,
implement `ISaveCapability<TContext>` and register it with
`TryAddGloamingCapability<TContext, TCapability>(lifetime)`:

```csharp
public static IServiceCollection AddReservationValidation<TContext>(this IServiceCollection services)
    where TContext : DbContext =>
    services.TryAddGloamingCapability<TContext, ReservationGuard<TContext>>();

internal sealed class ReservationGuard<TContext> : ISaveCapability<TContext>
    where TContext : DbContext
{
    public string Key => "reservations";

    public CapabilityPhase Phase => CapabilityPhase.Validate;

    public void Run(TContext context)
    {
        foreach (var entry in context.ChangeTracker.Entries<ReservationRow>())
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Reservations are append-only.");
    }
}
```

The service provider constructs the capability, so it takes its dependencies through its
constructor; a capability that takes scoped services registers with `ServiceLifetime.Scoped`.
Keys are ordinal, stable and feature-owned; choose unique keys. `registration` names the
service-collection call that registers the key, such as `AddAuditValidation`, and is the
declaration's annotation value. A save of a model that declares a key with no capability for its
context fails before any preparation runs, with
`Register the 'audit' capability for OrdersContext with services.AddAuditValidation.` The
registration uses native `TryAddEnumerable`: registering the same capability type again for a
context is ignored, and with another lifetime it throws `InvalidOperationException`. Two
capability types with one key for a context, a blank key or an undefined phase fail every save of
a model that declares a capability. Unselected capabilities are not run. The save coordinator reads
the model's declarations once per model and caches them on it.
`RequiresGloamingCapability(key)` reports whether a model declares a key, for a feature that must
refuse work its context's model doesn't select.

This is a two-phase save coordinator. Validators inspect completed candidates and should not introduce
new domain decisions. External context overrides/events/interceptors retain their native order.
Gloaming cannot reorder them. Earlier suppression is rejected for required capabilities; later
suppression is unsupported.

A save that fails in the save coordinator doesn't fault the context, as in native EF: after a
rejected validation or a cancellation, the same context can save again once the cause is fixed.
Capabilities that keep state guard it themselves: a failed event reaction dispatch faults the
scope's dispatcher. A dispatch that succeeded before a later binding failed has
consumed its facts, and the event reactions contract asks for a fresh scope after any error.
Don't save the context being saved from inside a capability, for example from an event reaction
handler that injects it: that nested save fails with
`Nested saving during a capability is unsupported.`. The outer save then fails too, with
`A nested save invalidated the capability operation.` if the capability swallowed the error, and
every later save in that context lease fails with the nested-save message, so continue with a
fresh context.

## Partitioned records for capability authors

An append-only capability whose records each belong to one partition, named by a storage key,
uses `PartitionedRecords`: `RequireKey(value, paramName)` accepts a nonblank key of at most
`MaxKeyLength` (200) characters. Its records implement `IPartitionedRecord`, and its mapping
calls `PartitionedRecords.RequireValidation(modelBuilder)`, which declares the shared
`partitioned-records` capability. The consumer registers that capability once per context with
`services.AddPartitionedRecordsValidation<TContext>(context => …)`, whose selector returns the
admitted partition. Its guard rejects every tracked `IPartitionedRecord` that is modified or
deleted and every inserted one outside the admitted partition, calling the selector once and only
when the save inserts. Agent history, agent checkpoints and conversation transcripts use it.

## The caller's transaction for capability authors

A capability whose work must commit or roll back with the caller's transaction asks
`CallerTransaction.FindOpen(context)` for it, not `Database.CurrentTransaction`. EF keeps the latter
after the ADO.NET transaction was committed, rolled back or disposed underneath it, or its
connection closed; `FindOpen` then returns null, as it does when the context has no transaction. It
runs no statement and accepts every isolation level. Throw `InvalidOperationException` when it
returns null. A read that may run without a transaction throws only when `CurrentTransaction` is not
null as well: that transaction has ended, and the caller believes the read is in it. To check that a
transaction kept from an earlier step is still the caller's, compare the two references.

It cannot see everything. Three endings still count as open:

- On Npgsql, the transaction ended and another began on the connection: Npgsql reuses the object.
- On Npgsql with pooling, the transaction was disposed and its connection closed, and another
  connection then took the same session and began one. `FindOpen` returns a transaction that now
  belongs to that connection.
- On Microsoft.Data.Sqlite, a `COMMIT` or `ROLLBACK` sent as SQL text ended it.

Where consumer code runs inside an operation and that matters, set a savepoint before it and release
it afterwards.

The event store, the event history and inline state readers, the aggregate rebuilder, the projection
runner, auditing, event reactions, conversation transcripts, agent stores and the EF inbox handler
use this check.

## The caller's cancellation for capability authors

A caller who cancels expects `OperationCanceledException`. EF on SQL Server can report a statement that
was cancelled while it waited on the server as `SqlException`, `DbUpdateException` or
`InvalidOperationException` instead, depending on the moment. A capability passes each EF call that it
runs itself through `CallerCancellation`:

```csharp
return await CallerCancellation.AwaitAndTranslateAsync(
    entries.Where(entry => entry.Sequence > after).ToArrayAsync(cancellationToken),
    cancellationToken);
```

When the token is cancelled and the call threw, it throws `OperationCanceledException` with the
caller's token and the original exception as the inner one. It translates an exception with a
`DbException` anywhere in its chain, a `DbUpdateException`, an `InvalidOperationException` and an
`OperationCanceledException` without the caller's token. Everything else is thrown unchanged, and a call
that completed returns its result even when the token is cancelled by then.

- Start the call with the same token. An exception thrown before the call has returned its task is not
  seen.
- Keep the capability's own refusals outside the call, because they are `InvalidOperationException`s too.
- The exception doesn't tell why the call failed: with the token cancelled, a unique violation is
  translated as well.
- `SaveChangesAsync` also runs the save guards and the consumer's interceptors. When one of them refuses
  with `InvalidOperationException` after the token was cancelled, the caller receives the cancellation
  with the refusal as the inner exception. The exception doesn't tell whether the save took effect:
  outside a transaction, EF can have committed it before the failure.
- Microsoft.Data.Sqlite doesn't interrupt a statement that waits for a lock. The call ends when the lock
  is released or the command timeout passes; only in the second case is there an exception to translate.

The event store, the event history and inline state readers, the aggregate rebuilder, conversation
transcripts, the agent stores and the EF connection and transaction sources of messaging use it.

## Boundaries

The coordinator never starts, commits or rolls back transactions. Feature requirements still apply:
local event reactions require a caller transaction before dispatch. On any failure, roll back/dispose
the transaction and dispose the scope. Retry the whole business operation from fresh state.
There is no acknowledgment, transaction binding, post-save drain or execution-strategy retry.

SQL/bulk writes, direct ADO.NET and [options without the save coordinator](#saves-that-no-guard-checks)
bypass this integration. Options built by hand on a caller's connection need the explicit
`ConfigureGloamingCapabilities` call. Feature-specific native
interception is installed by the owning optional package, outside this save coordinator. No template
preset is added.

The optional [PostgreSQL ownership adapter](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md)
installs its own native transaction/command interceptor with its registration and composes this save
coordinator. This package supplies no general native-interceptor registry and retains only
EF Core and DI abstractions dependencies.
