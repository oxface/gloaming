# Select Gloaming capabilities

These patterns work with native .NET composition. Add a Gloaming capability only where its
documented guarantee removes a technical obligation in the consuming application.
The package README is authoritative for the version in use.

## Package integration

Select published Gloaming packages from NuGet.org and pin the roots the application needs.
Keep dependency locks and check the selected package's target framework, native dependencies
and public contract. Keep application project references inside the application; consume
technical libraries as packages.

For changes to Gloaming itself, use native SDK candidate packing and the
[package smoke consumer](https://github.com/oxface/gloaming/blob/main/tests/PackageSmoke/README.md).
Use an actually published version in an application.

### Distribution boundary

[Release operations](https://github.com/oxface/gloaming/blob/main/docs/releases.md) describes
hosted NuGet delivery. Applications own their package pins, locks, migrations and upgrade
acceptance. A temporary candidate folder is useful for testing unpublished changes; it is not
required application infrastructure. Rebuilding source need not reproduce an existing archive's
bytes. Never replace an already published version with changed source.

### Read contracts for the adopted version

Start with the README included in the chosen package. Its nuspec repository commit identifies
the corresponding source revision. The source links in these patterns point to main for
navigation, also in a copy taken from a release tag; inspect the selected revision when applying
an older package's contract. Later changes on main do not change the package or the consuming
application's selected version.

For one protected EF/PostgreSQL operation, the [first-module walkthrough](first-module.md)
identifies the selected packages and executable examples.

| Requirement | Contract and selection |
| --- | --- |
| Actor/initiator attribution | [ActorIdentity](https://github.com/oxface/gloaming/blob/main/src/Gloaming.ActorIdentity/README.md), with optional native HTTP establishment |
| Selected tenant/tenantless context | [Tenancy](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/README.md), independent of actor identity |
| Ownership/protected saves and optional RLS | [Persistence](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Persistence/README.md) |
| Save coordinator: ordered native save preparation/validation | [EntityFrameworkCore](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EntityFrameworkCore/README.md) |
| Event-sourced aggregate writes/replay | [EventSourcing](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/README.md) |
| Stable JSON event names/upcasting/history | [Events](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Events/README.md) |
| Bounded JSON for JSONB storage | [Json](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Json/README.md), which Messaging, event storage and auditing apply to their payloads; applications can apply it to their own writers |
| Local fact capture/reactions | [EventReactions](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventReactions/README.md) |
| Explicit accepted-change audit | [Auditing](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Auditing/README.md) |
| Logical action/result retention | [CommandReceipts](https://github.com/oxface/gloaming/blob/main/src/Gloaming.CommandReceipts/README.md) |
| Durable inbox/outbox and selected continuations | [Messaging](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/README.md) |
| Typed evaluation of code, agents and workflows | [Evaluations](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Evaluations/README.md), without MAF or EF |
| Native MAF chat history and workflow checkpoints | [Agents](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Agents/README.md), persisted in the module's own EF context |
| Ordered visible conversation entries | [Conversations](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Conversations/README.md), independent of Agents and MAF |

These three AI families change no module structure, and the other families gain no AI
dependency.

## Integration obligations

Bind registrations and model/save configuration to the same typed context. Install the save
coordinator (`ConfigureGloamingCapabilities<TContext>(provider)`) on every options instance that
builds a context that saves, and register each capability its model declares. Without it no
Gloaming guard runs, and saves succeed without an error. For every selected capability, account
for native sync and async saving, required transaction isolation, failure disposal and its
supported mapping constraints. The save coordinator creates no generic transaction middleware
and never commits.

Establish required immutable actor/tenant context before resolving protected scoped persistence.
HTTP and worker ingress have different admission paths. RLS also requires native policies,
restricted credentials and transaction-local setup for reads as well as writes.

Keep explicit mappings, connection/credential roles, migrations and deployment ordering in the
application. Library scope or tenant metadata does not authorize access. Select transport-specific
packages only for the routes that need them.

## Reference application

[Wholesale](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/README.md) shows native
composition across Access, Sales and Inventory. Use its wiring and proof boundaries as examples;
application users, grants, stock rules, SQL roles and exact module graph are its own policy.
