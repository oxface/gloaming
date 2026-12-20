# Gloaming.EntityFrameworkCore

The save coordinator, through which Gloaming's save capabilities guard a context's saves, and a
staged-participation API for capability authors. Dependencies are EF Core and DI Abstractions;
this package depends on no feature family or provider.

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
coordinator, the participation transaction requirements and the stored reads on a real
PostgreSQL, SQL Server and SQLite database; the
[database support table](../../docs/compatibility.md#database-support) states what it proves and
each database's limits.

[Wholesale reaction tests](../../samples/Wholesale/IntegrationTests/Reactions/ReactionTests.Faults.cs)
separately prove real PostgreSQL saving and rollback with ownership and outbox roles. The [test guide](../../tests/README.md)
distinguishes library contracts, adopter wiring and Wholesale business assertions.

## Module composition

```csharp
services.AddTenantOwnershipValidation<OrdersContext, string>(db => db.RequiredTenant);
services.AddWorkflowValidation<OrdersContext>();
services.AddEventReactions<OrdersContext, OrdersModule>(events =>
    events.AddReaction<OrderSubmitted, ReserveAllowance>());
services.AddDbContext<OrdersContext>((provider, options) =>
    options.UseNpgsql(connection).ConfigureGloamingCapabilities<OrdersContext>(provider));
```

Feature packages supply the helpers above. Their model helpers declare requirements per context:
HasTenantOwnership, ConfigureWorkflows and ConfigureEventReactions in this example. Cached model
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
(`Entry(row).DetectChanges()`), and staged-participation guards detect nothing. The
[workflow composition proof](../Gloaming.Messaging/tests/WorkflowBehaviour/WorkflowBehaviour.ChangeDetection.cs)
saves a workflow turn with automatic detection on and off: the save scans the tracker twice with
it on, once in the save coordinator and once in EF, and not at all with it off.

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

    public void Run(TContext context) => ReservationParticipation.Verify(context);

    public Task RunAsync(TContext context, CancellationToken cancellationToken) =>
        ReservationParticipation.VerifyAsync(context, cancellationToken);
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

Messaging's due-intent, recurrence and contribution registration helpers select their dependencies
as separate bindings. Each selected protocol validates once per save.

This is a two-phase save coordinator. Validators inspect completed candidates and should not introduce
new domain decisions. External context overrides/events/interceptors retain their native order.
Gloaming cannot reorder them. Earlier suppression is rejected for required capabilities; later
suppression is unsupported.

A save that fails in the save coordinator doesn't fault the context, as in native EF: after a
rejected validation or a cancellation, the same context can save again once the cause is fixed.
Capabilities that keep state guard it themselves: a staged-participation guard that fails
latches that capability's state for the rest of the lease, and a failed event reaction dispatch
faults the scope's dispatcher. A dispatch that succeeded before a later binding failed has
consumed its facts, and the event reactions contract asks for a fresh scope after any error.
Don't save the context being saved from inside a capability, for example from an event reaction
handler that injects it: that nested save fails with
`Nested saving during a capability is unsupported.`. The outer save then fails too, with
`A nested save invalidated the capability operation.` if the capability swallowed the error, and
every later save in that context lease fails with the nested-save message, so continue with a
fresh context.

## Staged participation for capability authors

A capability that stages rows in the caller's native transaction, and leaves saving and commit to
the caller, needs its save guard to accept only the rows its operations proposed, in the same
context lease and native transaction. The `Gloaming.EntityFrameworkCore.CapabilityAuthoring`
namespace supplies that mechanism ([ADR 0047](../../docs/adr/0047-shared-staged-participation.md)).
Messaging's due intents, contribution sets, recurrence and workflows use it; audit uses its
transaction check and direct stored reads. Applications
that only consume those capabilities don't use this API.

```csharp
internal sealed class ReservationParticipation
{
    // Private: other code can add no proposal and present no evidence this guard accepts.
    private static readonly StagedParticipation<Proposal> Participation =
        new("reservation", ParticipationTransaction.NativeReadCommitted, new Rules());

    internal static void Stage(DbContext database, ReservationRow row)
    {
        var scope = Participation.For(database);
        try
        {
            scope.RequireTransaction();
            database.Add(row);
            var entry = database.Entry(row);
            entry.DetectChanges();
            scope.Add(new(row, entry.CurrentValues.Clone()));
        }
        catch
        {
            scope.Fail();
            throw;
        }
    }

    // Called from the capability's Run and RunAsync.
    internal static void Verify(DbContext database) => Participation.For(database).Verify();

    internal static Task VerifyAsync(DbContext database, CancellationToken cancellationToken) =>
        Participation.For(database).VerifyAsync(cancellationToken);

    private sealed class Rules : IParticipationRules<Proposal>
    {
        public IEnumerable<StoredParticipant> Inspect(
            DbContext database,
            IReadOnlyList<Proposal> proposals)
        {
            List<StoredParticipant> unchanged = [];
            foreach (var entry in database.ChangeTracker.Entries<ReservationRow>())
                if (entry.State != EntityState.Unchanged
                    && !proposals.Any(proposal => ReferenceEquals(proposal.Row, entry.Entity)))
                    throw new InvalidOperationException("Reservations come from Stage only.");

            foreach (var proposal in proposals)
            {
                var entry = database.Entry(proposal.Row);
                if (!ParticipantValues.Matches(entry.CurrentValues, proposal.Values)
                    || entry.State is not (EntityState.Added or EntityState.Unchanged))
                    throw new InvalidOperationException("Keep the staged reservation unchanged.");

                if (entry.State == EntityState.Unchanged)
                    unchanged.Add(new(entry));
            }

            return unchanged;
        }
    }

    private sealed record Proposal(ReservationRow Row, PropertyValues Values);
}
```

The capability keeps its proposal record, its rules against writes no proposal explains, its
allowed transitions and its messages. It gives its rules, an `IParticipationRules<TProposal>`, to
the `StagedParticipation` once, and every `Verify` runs them on the saving context. The API keeps
the rest, and the capability author takes on these obligations:

- **Lease association.** `For` returns the state of the context's current lease, identified by
  `DbContext.ContextId`, and the scope keeps that context, so its methods take none. A pooled
  instance receives a new lease each time it is rented, and the earlier lease's proposals, pin
  and latch are replaced. A scope obtained in an earlier lease rejects the new one.
- **Transaction requirement.** `RequireTransaction` runs before every staging operation, and
  `Verify` runs it again at save while proposals exist. The first call pins the current
  transaction wrapper and later calls require the same one. Every requirement needs an active
  native transaction, one that still returns its connection and isolation level; `Native` also
  rejects an ambient `Transaction.Current` and a transaction enlisted on the context, and
  `NativeReadCommitted` also requires ReadCommitted isolation. EF's wrapper stays current when its
  native transaction is committed, rolled back or disposed underneath it, or its connection closes.
  The requirement rejects that transaction with the scope's message when the provider refuses
  either value with `InvalidOperationException` or `ObjectDisposedException`, or returns no
  connection. Each driver the [provider suites](../../docs/compatibility.md#database-support) run does one of these in every
  case: Npgsql refuses the isolation level of a committed or rolled-back transaction and both
  values of a disposed one, and returns no connection once the connection closes; SqlClient and
  Microsoft.Data.Sqlite return no connection. A provider that keeps returning both values for
  an ended transaction passes the check, and its first command fails instead. Npgsql derives a
  native transaction's completion from its connection's transaction status and reuses the object,
  even a disposed one, for the next transaction begun natively on that connection; once the
  connection is in a transaction again, the object passes as the original. Microsoft.Data.Sqlite
  reports a ReadCommitted transaction as Serializable, so `NativeReadCommitted` rejects every
  SQLite transaction.
- **Failure latch.** Call `Fail` when a staging operation fails. A failed requirement check,
  capability rule or stored read latches the state too. A check the capability runs itself, such
  as a read of a row it changed with native SQL, calls `Fail` when it rejects. A latched lease
  rejects every later staging operation and save; the caller rolls back, disposes the context and
  retries the whole operation from fresh state.
- **Value comparison.** Clone snapshots after detecting the staged row with
  `Entry(row).DetectChanges()`. Don't scan the whole tracker: with automatic detection off, that
  would detect the consumer's own edits for it. `ParticipantValues.Matches`
  treats two `JsonElement` values as equal only when both are defined and structurally equal, two
  `DateTimeOffset` values only when instant and offset are equal, and other values through the
  property's value comparer. An `IPropertyComparison` override decides individual properties and
  returns `null` for the rest. `MatchesExceptGenerated` skips properties EF marks as generated
  (any `ValueGenerated` other than `Never`), such as values an `INSERT ... RETURNING` fills in
  after a save.
- **Stored reads.** `Verify` reads each `Unchanged` participant the rules return by key, in a
  transaction that meets the requirement, with a native synchronous read for sync saves and a
  cancellable asynchronous read for async saves. It compares every selected property, using the
  participant's override, and rejects a missing row. An `Unchanged` participant can be a genuine
  earlier save in the same transaction, premature `AcceptAllChanges` or a save a savepoint
  rollback undid; only its stored values tell them apart. By default the read selects every mapped
  column, so the saving role needs `SELECT` on all of them. A participant created with
  `Read: StoredRead.KeyAndGenerated` is read by key, selecting and comparing only the key and the
  scalar properties EF marks as generated, so the role needs `SELECT` on just those columns; its
  entity type must be one EF can query directly, not an owned type. It suits a row whose other
  columns the saving role may not read and whose insert returned its generated values: a row
  whose insert did not survive is missing, and another transaction's row under the same key has
  its own generated values. No Gloaming capability uses it.

A row-keyed capability, which keeps its evidence with each staged row instead of with the context
lease, keeps that association and its own transaction checks and messages. It checks the current
transaction with `ParticipationTransactions.Current(database, requirement)`, which returns the
current wrapper when it meets the requirement and `null` otherwise, by the same rules as
`RequireTransaction`; it pins and latches nothing and issues no command. Its save guard runs its tracked
rules, then passes the `Unchanged` participants to `StoredParticipants.Verify(name, unchanged)`
or `VerifyAsync`. These run the same reads and comparison as a scope's `Verify`, and the failure
message names the capability. They reject a participant that isn't `Unchanged`, or has an
undefined `StoredRead`, with `ArgumentException` before any read, check no transaction and latch
nothing.

An append-only capability whose records each belong to one partition, named by a storage key,
uses `PartitionedRecords`: `RequireKey(value, paramName)` accepts a nonblank key of at most
`MaxKeyLength` (200) characters. Its records implement `IPartitionedRecord`, and its mapping
calls `PartitionedRecords.RequireValidation(modelBuilder)`, which declares the shared
`partitioned-records` capability. The consumer registers that capability once per context with
`services.AddPartitionedRecordsValidation<TContext>(context => …)`, whose selector returns the
admitted partition. Its guard rejects every tracked `IPartitionedRecord` that is modified or
deleted and every inserted one outside the admitted partition, calling the selector once and only
when the save inserts. Agent history, agent checkpoints and conversation transcripts use it.

Every check can only reject a save. Code that builds its own `StagedParticipation` affects only
the saves its own guard checks. Raw SQL, bulk writes, omitted staging and omitted guards stay
outside the contract. The connection-free rules are proven in
[`StagedParticipationTests`](tests/EntityFrameworkCore.Tests/StagedParticipationTests.cs) and
PostgreSQL stored reads in the Messaging and Auditing capability suites.
`StoredRead.KeyAndGenerated` has no PostgreSQL proof. The Messaging (due intents, contributions
and recurrence between them), Workflows, EventSourcing and Auditing suites prove the transaction
check against natively committed, rolled-back and disposed Npgsql transactions. Due intents,
contributions and recurrence share the `NativeReadCommitted` rule, so each of the three Messaging
capabilities proves one ending.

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
