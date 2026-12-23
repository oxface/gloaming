# Gloaming.EntityFrameworkCore

The save coordinator, through which Gloaming's save capabilities guard a context's saves.
Dependencies are EF Core and DI Abstractions; this package depends on no feature family or provider.

The save coordinator is Gloaming's installed integration with the consumer's `SaveChanges`.
The consumer installs it per context, as a native EF interceptor, with
`ConfigureGloamingCapabilities`. It discovers nothing: it runs only the capabilities the context's
current model declares, through the registrations the consumer added for that context. Where it is
installed, it fails closed: a save on a context whose current model declares a capability with no
registration throws before any Gloaming capability runs, and names the registration to add. The
context's own `SaveChanges` override runs before the interceptor, and options without the save
coordinator get no coordinator validation. A capability's save guard has no other public entry
point. The Messaging outbox and inbox and command receipts have no save guard: they write their
rows with SQL on the caller's transaction.

The independent [coordinator contract suite](tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj) uses
only this library, native EF/Npgsql and DI, with no database connection or sample dependency:

```sh
dotnet test --project src/Gloaming.EntityFrameworkCore/tests/EntityFrameworkCore.Tests/EntityFrameworkCore.Tests.csproj
```

The [database behaviour suite](tests/TestSupport/DatabaseBehaviourTests.cs) runs the
coordinator on a real PostgreSQL, SQL Server and SQLite database; the
[database support table](../../docs/compatibility.md#database-support) states what it proves and
each database's limits.

[Wholesale reaction tests](../../samples/Wholesale/IntegrationTests/Reactions/ReactionTests.Faults.cs)
separately prove real PostgreSQL saving and rollback with ownership and outbox roles. The [test guide](../../tests/README.md)
distinguishes library contracts, adopter wiring and Wholesale business assertions.

## Module composition

```csharp
services.AddTenantOwnershipValidation<OrdersContext>();
services.AddEventReactions<OrdersContext, OrdersModule>(events =>
    events.AddReaction<OrderSubmitted, ReserveAllowance>());
services.AddDbContext<OrdersContext>((provider, options) =>
    options.UseNpgsql(connection).ConfigureGloamingCapabilities<OrdersContext>(provider));
```

Feature packages supply the helpers above. Their model helpers declare requirements per context:
HasTenantOwnership and ConfigureEventReactions in this example. Cached model
annotations contain stable keys, never scoped services. Runtime bindings are typed by context.
Another context's registration cannot enable a capability here. Storage declarations do not start
workers or invent integration-message mappings.

ConfigureGloamingCapabilities currently installs one native SaveChanges interceptor; its name allows
future configuration beyond interception. Repeated installation is idempotent. The save
coordinator keeps each context lease's operation apart, so contexts can share its options:
`AddDbContextFactory`, `AddPooledDbContextFactory` and context pooling serve all their contexts
from one installation, and a pooled instance starts each lease with a new operation.

The save coordinator resolves the registered capabilities from the provider given at
installation, once per model, and keeps them for the contexts built from those options. From
scoped `AddDbContext` configuration that is the operation's provider. A factory or pool gives the
root provider, which suits only singleton capabilities; event reactions and the PostgreSQL tenant
row-security capability are scoped, so their contexts use scoped `AddDbContext`. A
context built without DI installs the save coordinator from `OnConfiguring`, with a provider that
holds its registrations:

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
context is ignored. Two capability types with one key for a context, a blank key or an undefined
phase fail every save of a model that declares a capability. Unselected capabilities are not
run. The save coordinator reads the model's declarations once per model and caches them on it.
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

## Boundaries

The coordinator never starts, commits or rolls back transactions. Feature requirements still apply:
local event reactions require a caller transaction before dispatch. On any failure, roll back/dispose
the transaction and dispose the scope. Retry the whole business operation from fresh state.
There is no acknowledgment, transaction binding, post-save drain or execution-strategy retry.

SQL/bulk writes, direct ADO.NET and options omitting this extension bypass this integration.
Every runtime options instance that builds a saving context needs the save coordinator,
including options built outside `AddDbContext` on a caller's connection. Feature-specific native
interception is installed by the owning optional package, outside this save coordinator. No template
preset is added.

The optional [PostgreSQL ownership adapter](../Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md)
installs its own native transaction/command interceptor through UseRls and composes this save
coordinator. This package supplies no general native-interceptor registry and retains only
EF Core and DI abstractions dependencies.
