# Gloaming.EventReactions

Composable local event capture and bounded reactions. Consumers own the event meaning, object model,
subscriptions and persistence. Events can be ordinary records or value records; no event marker
or aggregate base is required, and the objects that own event buffers implement no interface.

| Package | Capability | Dependencies |
| --- | --- | --- |
| [Gloaming.EventReactions](Gloaming.EventReactions/README.md) | Buffer/sink, typed reactions, registry and ordered dispatcher | Platform only |
| [Gloaming.EventReactions.EntityFrameworkCore](Gloaming.EventReactions.EntityFrameworkCore/README.md) | Explicit source selectors and preparation before native saving | Core, `Gloaming.EntityFrameworkCore` (the save coordinator), EF Relational and DI Abstractions |

Use this capability for bounded local reactions. Required intra-module changes finish in the same
owning transaction. Prefer explicit application orchestration for complex dependencies or decisions
that need another reaction's result. The registry routes events; it does not infer a business graph.

A consumer can compose PendingEvents into an existing class hierarchy, select a buffer from a scoped
request, or raise plain facts through IEventSink<TModule>. The generic tag selects subscriptions and
the operation sink; it need not represent a module or impose a repository structure.

The [native EF tests](tests/TestSupport) raise plain-record facts
from a [dependency-free model](tests/Fixtures/ReactionFacts/README.md) and retain consumer-owned
inheritance and scoped non-entity source variants. EventReactions.Tests runs them on PostgreSQL,
EventReactionsSqlite.Tests on SQLite and EventReactionsSqlServer.IntegrationTests on SQL Server. The
[Sales consumer](../../samples/Wholesale/IntegrationTests/Scenarios/DomainEvents/README.md) supplies private domain facts
without making them framework types.

```sh
dotnet test --project src/Gloaming.EventReactions/tests/EventReactions.Tests/EventReactions.Tests.csproj
dotnet test --project src/Gloaming.EventReactions/tests/EventReactionsSqlite.Tests/EventReactionsSqlite.Tests.csproj
dotnet test --project src/Gloaming.EventReactions/tests/EventReactionsSqlServer.IntegrationTests/EventReactionsSqlServer.IntegrationTests.csproj
```

Read the [execution contract](docs/local-dispatch.md). Event sourcing, durable delivery,
business history and application workflow policy are separately selected capabilities.
