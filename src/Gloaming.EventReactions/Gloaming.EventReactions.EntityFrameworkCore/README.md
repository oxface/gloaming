# Gloaming.EventReactions.EntityFrameworkCore

Preparation for the [save coordinator](../../Gloaming.EntityFrameworkCore/README.md).
Dependencies are Gloaming.EventReactions, Gloaming.EntityFrameworkCore, EF Relational and DI
Abstractions. SQLite tests prove its behaviour, and a PostgreSQL test proves that a save stays in
the caller's transaction. It is not tested on SQL Server, because the package runs no SQL
([database support](../../../docs/compatibility.md#database-support)).

## Registration and sources

```csharp
services.AddDbContext<OrdersContext>(options => options.UseNpgsql(connection));
services.AddScoped<ImportRequest>();
services.AddEventReactions<OrdersContext, OrdersScope>(reactions => reactions
    .CollectFrom<Order>(order => order.Events)
    .CollectSources<ImportRequestEvents>()
    .AddReaction<OrderSubmitted, ReserveAllowance>());

// In OrdersContext.OnModelCreating:
modelBuilder.ConfigureEventReactions();
modelBuilder.Entity<Order>().Ignore(order => order.Events);

// The integration's selection of the scoped request's buffer.
sealed class ImportRequestEvents(ImportRequest request) : IPendingEventSource
{
    public IEnumerable<PendingEvents> Collect() => [request.Events];
}
```

`AddEventReactions` also installs the save coordinator on the context. Without it nothing dispatches
the events, and [some mistakes report nothing](../../Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks).

These are ordinary consumer classes and event records. CollectFrom<TEntity>(selector) selects
buffers from tracked entries of that registered type, including Deleted entries. It does not infer
sources through inheritance or scan unrelated properties. CollectSources<TSource>() supplies other
composed buffers, including scoped non-entity objects, through an IPendingEventSource that the save
resolves from the current operation provider on each wave; it registers TSource as a scoped service
when it has no registration. Sources are explicit integration obligations: omitted buffers are not
discovered, drained or validated. Capture deletion facts before detaching their source.

An application adapter can instead inject IEventSink<OrdersScope> to raise facts into the operation
buffer, which is always collected. Its first Raise fails when the context's model omits
ConfigureEventReactions, because no save of that model would dispatch the fact. A pure model may return facts to that adapter without referencing
this library. The tag selects routing and DI bindings; it does not prescribe module architecture.

Keep native context options, source selectors and typed reactions in the module/application registration
extension called by the host. Models contain stable requirements; scoped services remain outside them.
AddReaction<TEvent,TReaction> registers TReaction as a scoped service when it has no registration;
to construct it explicitly, register it yourself with native DI. Adding the same event and reaction type twice to one registration throws. Resolution is deferred until handling so reactions may inject the completed context.

Use one AddEventReactions registration per context, with a distinct tag for each independently bound
context, and one context instance per operation. A second registration for the same context throws
during service setup, including when it uses a different tag. Put all that context's reactions and
source selectors in its single registration. Context pooling, context factories, singleton/shared
options and concurrent operation work are unsupported. Register the context with scoped
`AddDbContext` and save the injected instance, the one the reactions receive. No event service is
injected into the context, and no save override is needed.

A save on another instance would lose what the reactions add to theirs, so it throws an
`InvalidOperationException` before any reaction runs and before anything is written, also when no
reaction uses the context:

```text
Event reactions of OrdersContext would receive another instance of it than the one saving: register it with AddDbContext, context and options both scoped (a singleton factory registered before AddDbContext leaves singleton options), and save the instance that the operation's scope provides.
```

- Under a pool, a singleton factory or a pooled factory, a save from a request scope is refused
  with or without events on Microsoft's container, because it cannot see the events that the scope
  raised.
- The same holds for `AddDbContext` with singleton options, and for `AddDbContextFactory`, which is
  singleton by default, registered before `AddDbContext`: EF keeps the first registration of the
  options. For such a factory, register it with `AddDbContextFactory(…, ServiceLifetime.Scoped)`
  instead. Swapping the two calls is not enough: a singleton factory cannot use scoped options, and
  with DI validation on the host does not start.
- A context that a scoped factory creates is refused when events are pending. Without events it
  saves. An event raised through the sink stays pending, and saving the scope's own context handles
  it. A transient context is likewise refused when events are pending, and saves without them.
- A context built by hand, when DI also registers its type, is refused when events are pending,
  and with or without them when its options were given the root provider. The save resolves the
  registered context from the provider it was given, so a registered context that cannot be built
  there fails even a save without events: give the hand-built context a provider that does not
  register the type.

These cases still lose an event without an error:

- When the context that the root provider itself holds is the one saved, as with a singleton context
  or one that a singleton captured, an event raised through `IEventSink` or a scoped source in a
  request scope is not handled.
- The refusal of a save without events and of a sink-raised event is proven on Microsoft's container
  only: under a container whose `IServiceProvider` is a new wrapper for each resolution (Autofac was
  measured), a pool or a singleton factory is refused for an entity-raised event and not for the
  others.
- A context built by hand with options given the root provider, whose type DI does not register,
  loses an event raised through a scoped `CollectSources` source.

With DI scope validation on, a pool, both singleton factories and singleton options fail earlier,
with the container's own `Cannot resolve scoped service … from root provider.`

## Saving and recovery

Begin the caller transaction, execute operations, save through any native SaveChanges overload, then
commit after saving returns. Pending events require an active context transaction. The adapter never
creates or commits one. Shared preparation drains every downstream wave; then the save coordinator
runs the selected feature validators before one native save, after one change-detection pass when
automatic change detection is on. With automatic detection off nothing detects a
reaction's direct edit to a tracked entity for it: the reaction calls `DetectChanges()` itself, or
an edit to an `Unchanged` entity is neither validated nor saved. Register the save guards
the context needs, such as those of tenant ownership and audit, separately.

Capture order is preserved across selected sources and the operation sink; handler order is stable
within an event. It does not infer business dependencies. Use explicit application orchestration for
complex sequences. The default bound is 128 reaction invocations per dispatch. Sync saving rejects
async-only reactions without blocking. A reaction stages local work without saving or committing
independent effects.

There is no Stage API, save acknowledgment, transaction-end binding or completion interceptor.
SaveChanges(false) retains native EF state: use ChangeTracker.AcceptAllChanges after success before
continuing work. Incorrectly accepting unsaved row changes does not withdraw their raised events.

On any error, roll back/dispose the transaction and discard the scope. Retry with fresh state and
a new business decision. Observed preparation/dispatch errors reject reuse; native write, concurrency,
cancellation and commit errors have no universal reuse guard. Successful saving does not establish
later caller commit or repair consumed buffers after rollback.

Do not raise events in persistence/completion callbacks: they can remain pending after saving succeeds.
Suppression, SQL/bulk writes, arbitrary tracker changes, options without the save coordinator and
automatic same-context retry are outside this contract. No tracker mirror, repository, durable queue,
event log, serializer, integration-message mapping or aggregate base is provided.

See [compiled registration](../tests/Behaviour/DirectOrdersRegistration.cs),
[scoped source tests](../tests/Behaviour/AdHocSourceBehaviour.cs) and the
[execution contract](../docs/local-dispatch.md).
