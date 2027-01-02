# Gloaming.EventReactions.EntityFrameworkCore

As part of `SaveChanges`, runs the reactions to the events that your EF Core entities raised, so that the reactions'
changes and your own are saved together in your transaction, or not at all.

## When to use it

- A change to one entity must change others in the same context and transaction.
- The entity raises an event and doesn't know who reacts.

[Gloaming.EventReactions](../Gloaming.EventReactions/README.md) says when a plain method call is better, and how
events are ordered. For work after the commit, use [Gloaming.Messaging](../../Gloaming.Messaging/README.md).

## Install

```bash
dotnet add package Gloaming.EventReactions.EntityFrameworkCore
```

It brings EF Core Relational, `Gloaming.EventReactions` and
[`Gloaming.EntityFrameworkCore`](../../Gloaming.EntityFrameworkCore/README.md), and no database provider. The package
runs no SQL and is tested on SQLite only ([database support](../../../docs/compatibility.md#database-support)).

## Example

```csharp
// In the registration:
services.AddDbContext<OrdersContext>(options => options.UseNpgsql(connection));
services.AddScoped<ImportRequest>();
services.AddEventReactions<OrdersContext, OrdersScope>(reactions => reactions
    .CollectFrom<Order>(order => order.Events)
    .CollectSources<ImportRequestEvents>()
    .AddReaction<OrderSubmitted, ReserveAllowance>());

// In OrdersContext.OnModelCreating:
modelBuilder.HasEventReactions();
modelBuilder.Entity<Order>().Ignore(order => order.Events);

// In the operation, with the injected OrdersContext:
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
order.Submit(); // raises OrderSubmitted on order.Events
await database.SaveChangesAsync(cancellationToken); // runs ReserveAllowance, then saves
await transaction.CommitAsync(cancellationToken);

// The buffer of a scoped object that is not an entity.
sealed class ImportRequestEvents(ImportRequest request) : IPendingEventSource
{
    public IEnumerable<PendingEvents> Collect() => [request.Events];
}
```

## Guides

- [Registration and sources](#registration-and-sources), and
  [events that are lost without an error](#events-that-are-lost-without-an-error).
- [One instance of the context](#one-instance-of-the-context) for the save and its reactions.
- [Saving and recovery](#saving-and-recovery).

## Registration and sources

`AddEventReactions<TContext, TModule>` takes all the reactions and sources of one context. A second call for the same
context throws `InvalidOperationException`, and so does a `TModule` that another context already uses. `TModule` is
any type of yours that names this set. The call also installs the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md#registration), without which nothing runs.

**Call `HasEventReactions()` in the context's model.** Without it every save throws `InvalidOperationException`, with or
without events, before anything is written. This check is on the options that EF's dependency injection builds: for
`AddDbContext`, `AddDbContextFactory` and their pooled forms. Options that you build yourself [don't have
it](#events-that-are-lost-without-an-error).

- **`CollectFrom<TEntity>(selector)`** takes the buffer of every tracked entity of that type, also of a derived type
  and of a deleted entity. `TEntity` can be a base type or an interface.
- **`CollectSources<TSource>()`** takes the buffers that your `IPendingEventSource` returns. Each wave of a save
  resolves `TSource` again, from the provider that the context's options were built with. It is registered as scoped
  unless you registered it.
- **`IEventSink<TModule>`** can be injected, to raise an event that belongs to no object. It is always collected. When
  the context's model lacks `HasEventReactions()`, its first `Raise` throws `InvalidOperationException`.
- **`AddReaction<TEvent, TReaction>()`** registers `TReaction` as scoped unless you registered it, and constructs it
  when its first event is handled, so it can inject the context. It handles events of exactly `TEvent`, not of a
  derived type. An event without a reaction fails the save. The same pair twice throws `InvalidOperationException`.
- **`MaxReactionInvocations`** is the most reaction calls in one save, 128 unless set.

### Events that are lost without an error

In these cases the reaction doesn't run, and nothing reports it:

- **No source returns the buffer.** That includes an entity that isn't tracked when you save, or was detached before.
- **`TSource`, as you registered it, doesn't return the buffer that the event was raised on.** A source that keeps its
  own `PendingEvents` works as scoped, the default. Registered as transient, before or after `CollectSources`, each
  wave gets a new source with an empty buffer. What counts is the lifetime of the buffer: a transient source that
  returns the buffer of a scoped service works, and a scoped source that returns the buffer of a transient service
  doesn't.
- **The model lacks `HasEventReactions()`, and you called `UseGloamingSaveCoordinator` yourself** on options that EF's
  dependency injection doesn't build. The event is in the buffer of an entity or of a `TSource`.
- **The options have no save coordinator.** See
  [saves that no guard checks](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks).
- **The context that the root provider itself holds is saved,** as with a singleton context or one that a singleton
  captured, and the event was raised in a request scope through `IEventSink` or a scoped source.
- **A context was built by hand with options that got the root provider,** its type isn't registered, and the event
  comes from a scoped `CollectSources` source.
- **The container wraps `IServiceProvider` anew for each resolution, as Autofac's does,** the context comes from a
  pool, a singleton factory or options that got the root provider, and the event was raised through `IEventSink` or a
  scoped source. Microsoft's container refuses [such a save](#one-instance-of-the-context).
- **You don't call `SaveChanges`,** because the change went through SQL, `ExecuteUpdate` or a bulk write.

In two more cases nothing is reported, although a reaction does run:

- **A singleton source has its own buffer.** The first save takes the buffer, whichever operation it belongs to. When
  another operation saves before yours, or yours never saves, the other one's save can handle your event.
- **An interceptor after the save coordinator suppresses the save.** The reactions have run and the events are gone,
  but nothing is written. This is
  [not supported](../../Gloaming.EntityFrameworkCore/README.md#failures-transactions-and-other-interceptors).

## One instance of the context

The reactions inject the context, so the one that is saved must be the one that the operation's scope provides.
Register it with a scoped `AddDbContext` and save the injected instance. A save on another instance would lose what
the reactions add to theirs, so it throws before any reaction runs and before anything is written:

```text
Event reactions of OrdersContext would receive another instance of it than the one saving: register it with AddDbContext, context and options both scoped (a singleton factory registered before AddDbContext leaves singleton options), and save the instance that the operation's scope provides.
```

| The context comes from | The save throws |
| --- | --- |
| A pool, or a singleton or pooled factory | With or without events |
| `AddDbContext` with singleton options, or with `AddDbContextFactory` registered before it | With or without events. EF keeps the first registration of the options. Use `AddDbContextFactory(…, ServiceLifetime.Scoped)`; swapping the two calls isn't enough. |
| A scoped factory, or a transient registration | When events are pending |
| Your own `new`, when the type is also registered | When events are pending, or always when its options got the root provider |

**The first two rows, and "always" in the last, are tested on Microsoft's container.** On one that wraps
`IServiceProvider` anew for each resolution, as Autofac's does, those contexts are refused only for an event of an
entity. A save without events passes, and an event raised through `IEventSink` or a scoped source
[is lost](#events-that-are-lost-without-an-error).

With DI scope validation on, a pool, a singleton factory and singleton options fail earlier, with the container's own
`Cannot resolve scoped service … from root provider.`

A context that you build by hand resolves the registered one from the provider in its options. When that one can't be
built there, even a save without events fails: give it a provider that doesn't register the type.

## Saving and recovery

Begin the transaction first. A save with pending events and no open transaction throws `InvalidOperationException`
("Begin the owning transaction before running event reactions."); this package never begins or commits one. A save
then:

1. runs all waves of reactions,
2. detects changes once, when automatic detection is on,
3. runs the save guards that you registered, such as those of tenancy or auditing,
4. saves once.

- **With automatic change detection off,** a reaction that edits a tracked entity calls `DetectChanges()` itself.
  Otherwise the edit is neither checked nor saved.
- **A reaction changes the context and doesn't save, commit or call outside.** Saving in a reaction throws.
- **`SaveChanges()` without `Async`** refuses a reaction that doesn't also implement
  `ISynchronousEventReaction<TEvent>`, with `InvalidOperationException`.
- **Don't raise events in a save interceptor or after the save.** They can stay pending although it succeeded.
- **`SaveChanges(false)`** leaves your rows pending as in EF: call `AcceptAllChanges()` after a success. Accepting
  them without a save discards the rows but not their events.

**After any failure, also of the save or the commit, roll back and discard the scope,** then load and decide again.
The events were removed before they were handled, and nothing puts them back. A failed reaction makes later saves of
the scope throw; after a failed write or commit nothing stops you from using the context again, so don't.

After you cancelled, a reaction that ends with a cancellation of another token, or with an exception
that has a `DbException` in its chain, makes the save throw `OperationCanceledException` with your
token and that exception inside.

## Not supported

- Context pools, singleton context factories and saving one context concurrently.
- Repeating a save on the same context, by yourself or through an EF retry.
- Storing events, sending them later or to another module, and a base class for aggregates.
