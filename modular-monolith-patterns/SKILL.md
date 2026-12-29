---
name: modular-monolith-patterns
description: Application patterns for a .NET modular monolith that owns its Contracts, persistence and native hosts. Use when initializing or adapting such an application, adding business modules, aggregates or browser portals, wiring durable work between modules, or adopting Gloaming packages.
license: Apache-2.0
---

# Modular monolith patterns

The target repository's instructions and explicit user decisions take precedence over the
defaults in these documents. Ask for missing decisions that change business meaning or require
credentials, and continue independent setup while those answers are pending. State ordinary
technical assumptions clearly.

Links that leave this folder lead to the Gloaming repository. Before following one that names
`main`, open this folder's `SKILL.md` and look for `github-pinned` in its front matter, which your
tool may not have shown you. If it is there, put its value in the place of `main` in the link.

## Workflow

1. Inspect the target repository's instructions, solution, tooling, existing architecture and
   working changes. Establish the application name, requested modules and aggregate roots,
   persistence choice per aggregate and the first behavior to prove. Preserve unrelated work.
2. Read [structure](references/structure.md). Adapt an existing application toward its
   boundaries; keep working public behavior and current project conventions unless the request
   changes them.
3. Follow the references below that the request needs, and only those.
4. Resolve [library integration](references/gloaming.md) against the package versions actually
   used. Essential contracts remain with each library. Implement one runnable path through the
   selected modules, native persistence and host.
5. Complete [verification](references/verification.md) for the selected path. In the application's
   architecture documentation, link to the [module map](references/structure.md#module-map) and
   record schemas, infrastructure, credentials and transaction ownership.

## References

**Rules**, for every application:

| Read | When |
| --- | --- |
| [Structure](references/structure.md) | Always, before choosing projects, folders or dependencies |
| [Data ownership](references/data-ownership.md) | Choosing schemas, database roles or reporting access; creating tables; using another module's data |
| [Modules](references/modules.md) | Adding or changing a module or an aggregate |
| [Bootstrap](references/bootstrap.md) | Initializing an application, or adding a missing host or AppHost |
| [Verification](references/verification.md) | Always, before reporting the work as done |

Two rules hold whatever else is chosen. A declared, tested map says which modules each module may
use, and it has no cycle. A module's data is reached through its Contracts, and for reports also
through the read-only [reporting role](references/data-ownership.md#the-reporting-role); never by
any other direct read, or by a foreign key, view or transaction across modules.

**Choices**, when the request raises the question:

| Read | When |
| --- | --- |
| [Libraries and tools](references/libraries.md) | Choosing a library or a .NET version; validation and expected failures; adding a tool or a shared npm package; setting up or sharing a CI workflow |
| [Portals](references/portals.md) | The application has a browser login, or gets another portal |
| [Messaging](references/messaging.md) | Choosing between a call and a message; a process across modules; adding a broker; command receipts |
| [Events](references/events.md) | Other modules must learn what happened; designing or changing an event |
| [Event sourcing](references/event-sourcing.md) | An aggregate is event-sourced |
| [Projections](references/projections.md) | Reading is too slow or spans many streams; storing derived data |
| [Replay](references/replay.md) | Filling or rebuilding a copy of another module's or service's data |
| [Extraction](references/extraction.md) | Moving a module into a service of its own, or judging whether to |

Prefer a live query to stored derived data. Stored derived data can be rebuilt from a named source,
and filling it sends nothing.

Use ASP.NET Core and EF Core directly, without a mediator or a messaging framework. An expected
failure is a case of the operation's result, not an exception.

Between modules, call the other module's Contracts by default. Send a durable message when the
effect must survive the caller, or when the receiver may be slow or absent. Internal events stay in
their module; what others receive is a separate, versioned type in Contracts.

Portals for different people or identity providers never share a backend host or a cookie, and every
host checks changing requests itself. Portals on separate hosts may share login code, never its
settings.

**Recipes**, for a selected technique:

| Read | When |
| --- | --- |
| [First module](references/first-module.md) | The first protected, state-stored operation with audit |
| [.NET, React and Vite](references/dotnet-react-vite.md) | That browser stack is selected |
| [Entity work](references/entity-work.md) | Workers must exclude each other for one entity |
| [Kafka](references/kafka.md) | Kafka is the selected transport |
| [Library integration](references/gloaming.md) | Selecting or wiring Gloaming packages |

## Interpret the request

"Start with modules X (AggregateA, AggregateB) and Y (AggregateE with event sourcing)" selects two
modules, not three projects for three aggregates:

| Module | Aggregate roots | Persistence |
| --- | --- | --- |
| X | AggregateA, AggregateB | Native state-stored EF by default |
| Y | AggregateE | Event-sourced aggregate with required inline state |

Each module owns a context, schema, migrations, named connection and, by default, a restricted
database role. Aggregate boundaries stay inside their module; another module calls its Contracts.
A module can mix persistence styles when explicitly required. API style is an application choice;
match the existing style, using minimal APIs for a new HTTP host unless requested otherwise.

When only aggregate names are supplied, establish the named boundaries and a minimal labelled
create/load example. Keep business invariants and additional process stages tied to actual
requirements. A timer, saga, broker or cross-module write is not implied by having two modules.

## Completion

The requested modules are registered and reachable through real application operations.
Chosen persistence and migrations work; required identity and tenant context is established;
tests prove accepted and rejected work, isolation and rollback. The report names the commands
actually run, remaining configuration and unsupported behavior. An empty project graph alone is
not completion.
