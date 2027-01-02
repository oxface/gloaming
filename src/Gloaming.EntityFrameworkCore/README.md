# Gloaming.EntityFrameworkCore

The save coordinator: one EF Core interceptor per context, through which Gloaming's save capabilities
check, or add to, what a context saves.

A save capability is a guard or a preparation that a feature package runs inside your `SaveChanges`, such
as the tenant ownership guard, the audit guard and event reactions.

## When to use it

Mostly without noticing. A feature package brings this one, and its registration installs the save
coordinator. Read this page:

- to register the capabilities of [your contexts](#registration), or to use them in a context that
  EF's dependency injection doesn't build;
- to make a save without its guards [fail](#make-a-missing-registration-fail), and to know [which
  saves no guard checks](#saves-that-no-guard-checks);
- to [verify in a test or at startup](#verify-a-context) that a context runs what its model declares;
- to tell [a deadlock or a serialization failure on PostgreSQL](#serialization-failures-and-deadlocks-on-postgresql)
  from a stale version;
- to register [the context factory of a store](#the-context-factory-of-a-store), such as the agent
  history or the conversation transcript;
- to write [a capability of your own](#execution-and-extension).

The Messaging outbox and inbox and command receipts have no save guard: they write their rows with SQL on
the caller's transaction.

## Install

The feature packages bring it. To write a capability of your own, install it:

```bash
dotnet add package Gloaming.EntityFrameworkCore
```

It brings EF Core, EF Core Relational and [`Gloaming.AdoNet`](../Gloaming.AdoNet/README.md), and no
database provider.

## Example

```csharp
services.AddDbContext<OrdersContext>(options => options.UseNpgsql(connection));
services.AddTenantOwnershipSaveGuard<OrdersContext>();
services.AddEventReactions<OrdersContext, OrdersModule>(events =>
    events.AddReaction<OrderSubmitted, ReserveAllowance>());
```

The model of the context declares what its saves require, here with the feature packages'
`HasTenantOwnership` and `HasEventReactions`.

## Guides

- [Gloaming's tables in your EF migrations](docs/mapped-tables.md): what to do after a Gloaming update,
  for a table you already have and for one you rename.
- [`Gloaming.EntityFrameworkCore.Sqlite`](Gloaming.EntityFrameworkCore.Sqlite/README.md), the second
  package of this family: `UseSqliteStrictTables()` for the SQLite mappings of Gloaming's tables.
- [Database support](../../docs/compatibility.md#database-support): what is tested on PostgreSQL, SQL
  Server and SQLite, and the limits of each.

## Registration

Registering a capability for a context installs the save coordinator on the options that EF's dependency
injection builds for that context, through EF's `ConfigureDbContext`: for `AddDbContext`,
`AddDbContextFactory` and their pooled forms. A repeated registration installs nothing more.

The save coordinator discovers nothing. It runs only the capabilities that the context's model declares,
through the registrations you added for that context type; a registration for another context enables
nothing here.

Where the save coordinator is installed, a save fails when the model declares a capability that is not
registered: it throws before any capability runs, and names the registration to add. **Where it is not
installed, nothing reports a missing registration**, and the save succeeds unchecked. That is so for a
context with no registered capability at all, and for
[hand-built options or a wrong type argument](#saves-that-no-guard-checks). To make such saves fail too,
let the context [install the save coordinator itself](#make-a-missing-registration-fail).

EF applies a context's configurations in registration order, so the save coordinator runs among the
context's interceptors where its first capability registration stands. Register the capabilities
after `AddDbContext` if your own interceptors add or edit rows. Registered before it, the guards
check the rows first: a row that an interceptor then adds or edits is saved unchecked, and a row
that an interceptor would have completed, for example by setting its owner, is refused. A later
`UseGloamingSaveCoordinator` call doesn't move the save coordinator.

The context's own `SaveChanges` override runs before the interceptors.

### Lifetimes and pools

The save coordinator resolves the capabilities from the provider that the options were built with, once
per model, and keeps them for the contexts built from those options. Under scoped `AddDbContext` that is
the operation's provider. A pool or a singleton factory gives the root provider, which suits only
singleton capabilities.

Event reactions and the PostgreSQL tenant row security capability are scoped, so their contexts use
scoped `AddDbContext`. Under a pool or a singleton factory, such a context fails with
`Cannot resolve scoped service … from root provider.` only when DI scope validation is on. .NET hosts
turn it on by default only in Development; without it the capability works on the root scope's services,
not the operation's, and event reactions
[refuse the save](../Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md#one-instance-of-the-context).

Contexts can share the options and so the save coordinator, which keeps the saves of each apart. A pooled
context starts anew each time the pool hands it out.

### Options that you build yourself

Options that EF's dependency injection doesn't build need the explicit call, also those for a context on a
caller's connection. A context built without DI installs the save coordinator from `OnConfiguring`, with a
provider that holds its registrations:

```csharp
public sealed class LedgerContext(DbContextOptions<LedgerContext> options) : DbContext(options)
{
    // The guards are singletons, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddAuditSaveGuard<LedgerContext>()
        .BuildServiceProvider();

    // OnConfiguring runs for each instance, on options built from the ones passed in.
    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseGloamingSaveCoordinator<LedgerContext>(Capabilities);
}
```

### Make a missing registration fail

A context can install the save coordinator itself, with a provider that holds no registration:

```csharp
public sealed class SalesDbContext(DbContextOptions<SalesDbContext> options) : DbContext(options)
{
    // Holds no registration. A context whose options already have the save coordinator keeps that one.
    private static readonly ServiceProvider NoCapabilities =
        new ServiceCollection().BuildServiceProvider();

    protected override void OnConfiguring(DbContextOptionsBuilder options) =>
        options.UseGloamingSaveCoordinator<SalesDbContext>(NoCapabilities);
}
```

Every save of a `SalesDbContext` then runs the capabilities that its model declares, or throws, for
example, `Register the 'audit' capability for SalesDbContext with services.AddAuditSaveGuard.` That holds
wherever the context was built, in tests too, and nobody has to remember a call. Do this in each context
whose model declares a save capability. The registrations stay as they are, and so does the place of
the save coordinator among the interceptors.

A context that is meant to save without guards, such as one that writes setup data, fails too and needs
its registrations. The pattern has these limits:

- **Name the type that the registrations name.** When `OnConfiguring` stands in a base class and names
  that class, a context registered as the derived type gets a second save coordinator, and every save
  fails.
- **A pooled context without any registration fails on its first use,** with EF's message that
  `OnConfiguring` cannot modify the options. That message doesn't name the registration.
  [`VerifySaveCapabilities`](#verify-a-context) ends with the same message there. With one capability
  registered, pooling works.
- **On options built by hand, the message still says to register.** The repair there is
  `UseGloamingSaveCoordinator<TContext>(provider)` on those options, with the provider that holds the
  registrations, or `UseRls<TContext>(provider)` for
  [row security](../Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md).
- **It doesn't see everything:** a declaration that the model lacks, a write that doesn't go through
  `SaveChanges`, an interceptor that adds rows after the guards ran, options with the save coordinator
  but without `UseRls`, and the policies in the database, which `TenantRls.VerifyAsync` checks.

### Verify a context

`VerifySaveCapabilities` checks one context instance before its first save, in a test or at startup:

```csharp
IReadOnlyList<string> verified = db.VerifySaveCapabilities();
```

It returns the keys of the capabilities that the model declares, in ordinal order, and an empty list when
it declares none, so a test can also notice a missing declaration. When any is not registered, it throws
one `InvalidOperationException` that lists every missing registration, where a save names only the first.
When the model declares at least one capability and the context has no save coordinator, the message says
that too.

It selects the capabilities as a save does and constructs them, but runs none. So it uses no database, and
needs no tenant and no transaction beyond what the context's own constructor and model need. A save
coordinator for an unrelated context type, a blank or repeated key and an undefined phase are refused as
in a save.

When the model declares at least one capability, a pass says only that this instance has a save coordinator
with a capability for each declared key. When it declares none, a context without a save coordinator passes.
Another instance can have other options, and what the
[pattern above](#make-a-missing-registration-fail) doesn't see, the call doesn't see either. So prefer the
pattern, which covers every instance, and add the call where you want the whole list at once.

### Saves that no guard checks

`ExecuteUpdate`, `ExecuteDelete`, SQL and bulk writes don't go through `SaveChanges`, so no guard sees
them.

These mistakes report nothing, and the save succeeds unchecked. When the context
[installs the save coordinator itself](#make-a-missing-registration-fail), the first three fail the save;
the last one still reports nothing:

- Options built by hand, without `UseGloamingSaveCoordinator<TContext>(provider)`, have no save
  coordinator, even when the container holds the registrations.
- A context with no capability registered has no save coordinator, so nothing reports the
  registrations its model declares. Once one is registered, a save fails on the first missing one
  and names it.
- A registration whose type argument isn't the context type that EF builds, such as its base class,
  installs nothing on that context.
- Where the context's first capability registration stands before the call that adds one of your
  interceptors, the guards run before that interceptor, and a row it adds or edits is saved
  unchecked.

## Serialization failures and deadlocks on PostgreSQL

Npgsql 11 reports a serialization failure (`40001`) and a deadlock (`40P01`) during `SaveChanges` as a
`DbUpdateConcurrencyException`, like a stale version. A handler that answers that exception with a conflict
then tells the caller that the version was stale when it was not. Exclude both:

```csharp
catch (DbUpdateConcurrencyException failure)
    when (!DatabaseFailures.IsSerializationFailureOrDeadlock(failure))
{
    return new ProfileChangeResult.Conflict();
}
```

The method reads `DbException.SqlState` of the exception and then along its `InnerException` chain, so a
wrapper around the database's exception doesn't hide it. Of an `AggregateException` the chain holds only the
first inner exception: check the others yourself. The method needs no registration. After true, roll back;
whether to run the whole operation again is your decision.

**It covers PostgreSQL only.** The drivers for SQL Server and SQLite leave `SqlState` null, so a deadlock on
SQL Server (error 1205) returns false.

## The context factory of a store

Some stores take your context and an `IDbContextFactory<TContext>` for it. Such a store saves its row on a
context of its own from the factory, on your context's connection and in its transaction, if one is open,
so that it saves nothing else that your context tracks. Register both with one call:

```csharp
services.AddDbContextFactory<DocumentsDbContext>(
    options => options.UseNpgsql(connection), ServiceLifetime.Scoped);
```

- **The factory is scoped**, so that its contexts get the services of the same operation as the injected
  context, and so admit the same partition. See [a factory with the wrong
  lifetime](#a-factory-with-the-wrong-lifetime).
- **The factory is not pooled.** With `AddPooledDbContextFactory` the store's write throws
  `InvalidOperationException` and stores nothing, because a pool would hand the caller's connection to the
  context's next user.

The packages of these stores each register a scoped service that takes both, so that a class of yours
injects that service and not the factory: `AddAgentHistory`, `AddAgentCheckpoints` and
`AddConversationTranscript`. None of them registers the factory or the save guard.

### A factory with the wrong lifetime

`AddDbContextFactory` registers a singleton unless you name another lifetime. A context that takes no
scoped service works with that call alone. For a context that takes one, such as the tenant of the
operation, the factory's contexts get the services of the root scope instead of the operation's. With the
singleton call alone, so does the context that you inject, because it comes from the same factory. When
`AddDbContext` stands before the call, only the factory's contexts do.

What you see depends on the validation of the service provider:

| Validation | The singleton call alone | `AddDbContext`, then the singleton call |
| --- | --- | --- |
| `ValidateScopes` | Resolving the context throws `Cannot resolve scoped service … from root provider.` | Resolving the factory, or a service that takes it, throws `Cannot consume scoped service … from singleton …`, also for a context without scoped services |
| `ValidateOnBuild` too | The same: building the provider doesn't notice it | Building the provider throws |
| Neither | A store's write for the operation's partition is refused, and stores nothing | The same |

The message of the refusal depends on the service that holds the partition. If it has a default value,
[the guard](#partitioned-records-for-capability-authors) refuses with "The record belongs to another
partition than the one its context admits. If a store wrote it, register the store's context factory as
scoped." With the tenant of [`Gloaming.Tenancy`](../Gloaming.Tenancy/README.md) it is "Tenant context has
not been initialized."

.NET hosts turn both validations on by default only in Development. To find the mistake early, turn them
on in every environment, or in a test that builds your application's provider and resolves the context and
its factory from a scope:

```csharp
await using var provider = services.BuildServiceProvider(
    new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
await using var scope = provider.CreateAsyncScope();
scope.ServiceProvider.GetRequiredService<DocumentsDbContext>();
scope.ServiceProvider.GetRequiredService<IDbContextFactory<DocumentsDbContext>>();
```

## Execution and extension

A save, sync or async, runs the declared capabilities of the `Prepare` phase and then those of the
`Validate` phase, in registration order within each phase. So a validator sees the rows that a
preparation added, even when it is registered first. Validators inspect the rows and don't change them.

An async save calls `RunAsync`, whose default implementation calls `Run`; a capability that reads the
database or prepares asynchronously implements it. A capability that can't run synchronously rejects a
sync save, as event reactions do for a reaction without sync support.

### Write a capability

Declare it with `HasSaveCapability(key, registration)` during model construction, implement
`ISaveCapability<TContext>` and register it with
`AddSaveCapability<TContext, TCapability>(lifetime)`:

```csharp
public static IServiceCollection AddReservationSaveGuard<TContext>(this IServiceCollection services)
    where TContext : DbContext =>
    services.AddSaveCapability<TContext, ReservationGuard<TContext>>();

internal sealed class ReservationGuard<TContext> : ISaveCapability<TContext>
    where TContext : DbContext
{
    public string Key => "reservations";

    public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

    public void Run(TContext context)
    {
        foreach (var entry in context.ChangeTracker.Entries<ReservationRow>())
            if (entry.State is EntityState.Modified or EntityState.Deleted)
                throw new InvalidOperationException("Reservations are append-only.");
    }
}
```

- **Construction.** The service provider constructs the capability, so it takes its dependencies through
  its constructor. One that takes scoped services registers with `ServiceLifetime.Scoped`.
- **Key.** Keys are compared ordinally and stored in the model, so choose a unique one and keep it.
- **`registration`** names the service-collection call that registers the key. If it is missing,
  a save fails where the save coordinator is installed, with
  `Register the 'audit' capability for OrdersContext with services.AddAuditSaveGuard.` Elsewhere
  [the save succeeds unchecked](#saves-that-no-guard-checks).
- **Registered twice.** The same capability type again for a context is ignored, and with another lifetime
  it throws `InvalidOperationException`. Two capability types with one key for a context, a blank key or
  an undefined phase fail every save of a model that declares a capability.
- **Asking the model.** `IsSaveCapabilityRequired(key)` reports whether a model declares a key, for a
  feature that must refuse work when the context's model doesn't.

### Change detection

When a `Validate` capability is declared and automatic change detection is on, the save coordinator
runs one full change-detection pass before the validators and suspends automatic detection while
they run, so a validator's `Entries()` call doesn't scan the tracker again; EF's own detection
still runs after the save coordinator. That pass is the only one the save coordinator adds, and it adds
none for `Prepare` capabilities alone. Those run with automatic detection as you set it, so one that
reads `Entries()` still scans when it is on.

With automatic detection off, the save coordinator detects nothing, as EF doesn't: the capabilities and
the save see only the states the tracker already holds. An undetected edit to an `Unchanged` entry is
neither validated nor saved; `Added` entries and properties already marked modified are checked and
written with their current values. Call `ChangeTracker.DetectChanges()` before saving, as EF requires; a
reaction that edits tracked entities directly does the same. With it off, Gloaming's own staging
operations detect only the rows they change (`Entry(row).DetectChanges()`), and Gloaming's guards detect
nothing.

### Failures, transactions and other interceptors

A save that fails in the save coordinator doesn't fault the context, as in EF: after a rejected
validation or a cancellation, the same context can save again once the cause is fixed. When a
capability, such as an event reaction, ends after you cancelled with a cancellation of another
token, or with an exception that has a `DbException` in its chain, the save throws
`OperationCanceledException` with your token and that exception inside. Any other failure of a
capability is thrown as it is. An unrelated database error that arrives after the cancellation is
reported the same way, so read the inner exception before you save again. EF has written nothing by
then, but what the capabilities did stays done. Capabilities that keep state guard it themselves: a
failed event reaction dispatch faults the scope's dispatcher, and a dispatch that succeeded before a
later capability failed has consumed its events, so event reactions ask for a fresh scope after any
error.

The save coordinator never starts, commits or rolls back a transaction, and it retries nothing. What a
feature needs still applies: event reactions require the caller's transaction before they dispatch. To
retry an operation, roll back, dispose the scope and run the whole operation again from fresh state.

Don't save the context being saved from inside a capability, for example from an event reaction
that injects it: that nested save fails with
`Nested saving during a capability is unsupported.`. The outer save then fails too, with
`A nested save invalidated the capability operation.` if the capability swallowed the error, and
every later save in that context lease fails with the nested-save message, so continue with a
fresh context.

Your context's overrides, events and other interceptors keep the order that EF gives them, which Gloaming
can't change. If an earlier interceptor suppresses the save of a model that declares a capability, the save
throws. Suppressing it in a later interceptor is not supported.

## Partitioned records for capability authors

An append-only capability whose records each belong to one partition, named by a storage key,
uses `PartitionedRecords`: `RequireKey(value, paramName)` accepts a nonblank key of at most
`MaxKeyLength` (200) characters, without a character below U+0020, an unpaired
surrogate or a trailing space. Its records implement `IPartitionedRecord`, and its mapping calls
`PartitionedRecords.RequireSaveGuard(modelBuilder)`, which declares the shared
`partitioned-records` capability. Agent history, agent checkpoints and conversation transcripts are such
records.

The application registers that capability once per context with
`services.AddPartitionedRecordsSaveGuard<TContext>(context => …)`, whose selector returns the
admitted partition; a second registration for the context throws `InvalidOperationException`. The guard
rejects every tracked `IPartitionedRecord` that is modified or deleted and every inserted one outside the
admitted partition, calling the selector once and only when the save inserts.

## The caller's transaction for capability authors

A capability whose work must commit or roll back with the caller's transaction asks
`CallerTransaction.FindOpen(context)` for it, not `Database.CurrentTransaction`. EF keeps the latter
after the ADO.NET transaction was committed, rolled back or disposed underneath it, or its
connection closed; `FindOpen` then returns null, as it does when the context has no transaction. It
runs no statement and accepts every isolation level. Throw `InvalidOperationException` when it
returns null. To check that a transaction kept from an earlier step is still the caller's, compare
the two references.

Work that may run without a transaction, such as a read, calls
`CallerTransaction.RequireOpenOrNone(context, "A history read")` instead. It throws
`InvalidOperationException` only when `CurrentTransaction` is not null and has ended: the caller
believes that the work is in it. The text is the subject of the message's sentence.

Neither can see everything. Three endings still count as open:

- On Npgsql, the transaction ended and another began on the connection: Npgsql reuses the object.
- On Npgsql with pooling, the transaction was disposed and its connection closed, and another
  connection then took the same session and began one. `FindOpen` returns a transaction that now
  belongs to that connection.
- On Microsoft.Data.Sqlite, a `COMMIT` or `ROLLBACK` sent as SQL text ended it.

Where the application's code runs inside an operation and that matters, set a savepoint before it and
release it afterwards.

A capability that saves rows of its own does so on a context of its own, so that it saves nothing else
that the caller's context tracks. `CallerTransaction.CreateContextAsync` creates that context from a
factory, on the caller's connection:

```csharp
CallerTransaction.RequireOpenOrNone(database, "A note write");

await using var own = await CallerTransaction.CreateContextAsync(contexts, database, cancellationToken);
own.Add(note);
await CallerCancellation.AwaitAndTranslateAsync(SaveAsync(), cancellationToken);

async Task<int> SaveAsync() => await own.SaveChangesAsync(cancellationToken);
```

The context is in the current transaction of `database` when there is one, and otherwise commits on its
own. You save and dispose it. Where the write requires a transaction, pass the one that `FindOpen`
returned instead of the caller's context, `transaction.GetDbTransaction()`: the write then cannot run
outside it. For a context that already exists, such as the one of a dependency injection scope,
`CallerTransaction.JoinAsync(context, transaction, cancellationToken)` puts it on the transaction's
connection and in the transaction; whoever created it still saves and disposes it. Join it before it
first uses its database: a context whose own connection is open is refused, unless that is the
transaction's connection, because EF would drop the open one without an error. A transaction that has ended
is refused too, and a join that fails later leaves the context on the new connection, so dispose it.

None of the three accepts a pooled context: the caller's connection would stay on it, and the pool's next
user would work on that connection. They throw `InvalidOperationException`, so register the context or its
factory without pooling. To refuse such a registration before there is a transaction, as when a worker
starts, call `CallerTransaction.RequireUnpooled(context)`.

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

Three limits reach the application that cancels:

- **The cancellation doesn't tell why the call failed.** A unique violation, a lost race or a lost
  connection that arrives after the token was cancelled is reported the same way. Read the inner
  exception before you repeat the call.
- **A cancelled save doesn't tell whether it took effect.** Outside a transaction, EF can have committed
  it before the failure. `SaveChangesAsync` also runs the save guards and your interceptors: when one of
  them refuses with `InvalidOperationException` after the token was cancelled, you receive the
  cancellation with the refusal as the inner exception.
- **On SQLite, a statement that waits for a lock is not interrupted.** The call ends when the lock is
  released or the command timeout passes; only in the second case is there an exception to translate.

For the capability:

- Start the call with the same token. An exception thrown before the call has returned its task is
  not seen. An override of `SaveChangesAsync` can throw one, so await a save in an `async` method of
  your own and pass that method's task.
- Keep the capability's own refusals outside the call, because they are `InvalidOperationException`s too.
- The exception doesn't tell why the call failed: with the token cancelled, a unique violation is
  translated as well.
