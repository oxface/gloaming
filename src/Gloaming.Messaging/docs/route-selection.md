# Selecting outbox routes

A module outbox can contain messages for several independently composed publishers. Set
`OutboxDispatchOptions.RouteKeys` on each PostgreSQL dispatcher when one publisher handles only
part of that outbox:

```csharp
services.AddPostgresOutboxDispatcher<SalesOutboxDbContext, InventoryPublisher>(
    SalesDbContext.Outbox,
    new(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(100))
    {
        RouteKeys = ["inventory.reserve-stock", "inventory.release-reservation"],
    });
```

A service container holds one dispatcher per store. A second `AddPostgresOutboxDispatcher` for
the same store throws `InvalidOperationException`, so compose each publisher with its route
keys in its own container, such as a separate worker process. A directly constructed
`PostgresOutboxDispatcher<TStore>` takes the same options.

The options type is in `Gloaming.Messaging`; native claim SQL is in
`Gloaming.Messaging.Postgres`. Neither depends on a transport or sample.
`IReadOnlyCollection<string>? RouteKeys` defaults to null, preserving selection of all routes.
An empty collection, null entry or whitespace entry throws `ArgumentException` during
registration or when the dispatcher is resolved, before database I/O. Keys are exact and
case-sensitive; whitespace is not trimmed. Each resolved dispatcher copies the supplied
collection once. Configuration changes require a fresh dispatcher; changing a mutable input
cannot retarget a live dispatcher.

PostgreSQL claims apply a parameterized `destination COLLATE "C" = ANY(@routeKeys)` predicate
before `FOR UPDATE SKIP LOCKED`. The predicate is omitted for null. Excluded rows retain attempts,
revision, lease and completion state. Disjoint publishers can progress concurrently. Existing
native lease completion, failure accounting and uncertain transport acceptance semantics remain.
A message for an unconfigured route waits until an eligible publisher is deployed; consumer
composition owns that deployment policy and operational monitoring.

This is a route claim selector, not a router, migration mechanism or authorization boundary.
It makes no owner/tenant security claim. Database credentials, grants and RLS still determine
which rows and operations are authorized. Arbitrary publisher code is trusted in its process.

Wholesale's restricted broker publisher and local reservation publisher each select their own
routes from the Sales outbox; a worker runs one of them. Provider PostgreSQL proofs cover
unchanged excluded rows, concurrent disjoint selection, quoted literal parameterization, copied
mutable input and invalid options. Wholesale's local and broker route tests run each worker's
real registration with an older unselected row and check that it stays unclaimed while the
selected work is published.
