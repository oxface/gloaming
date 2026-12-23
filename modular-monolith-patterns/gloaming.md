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
[package smoke consumer](../tests/PackageSmoke/README.md).
Use an actually published version in an application.

### Distribution boundary

[Release operations](../docs/releases.md) describes
hosted NuGet delivery. Applications own their package pins, locks, migrations and upgrade
acceptance. A temporary candidate folder is useful for testing unpublished changes; it is not
required application infrastructure. Rebuilding source need not reproduce an existing archive's
bytes. Never replace an already published version with changed source.

### Read contracts for the adopted version

Start with the README included in the chosen package. Its nuspec repository commit identifies
the corresponding source revision. A copy of these patterns links to the source at the release
tag it was copied from.

For one protected EF/PostgreSQL operation, the [first-module walkthrough](first-module.md)
identifies the selected packages and executable examples.

| Requirement | Contract and selection |
| --- | --- |
| Actor/initiator attribution | [ActorIdentity](../src/Gloaming.ActorIdentity/README.md), with optional native HTTP establishment |
| Selected tenant/tenantless context | [Tenancy](../src/Gloaming.Tenancy/README.md), independent of actor identity |
| Ownership/protected saves and optional RLS | [Persistence](../src/Gloaming.Persistence/README.md) |
| Save coordinator: ordered native save preparation/validation | [EntityFrameworkCore](../src/Gloaming.EntityFrameworkCore/README.md) |
| Event-sourced aggregate writes/replay | [EventSourcing](../src/Gloaming.EventSourcing/README.md) |
| Stable JSON event names/upcasting/history | [Events](../src/Gloaming.Events/README.md) |
| Bounded JSON for JSONB storage | [Json](../src/Gloaming.Json/README.md), which Messaging, event storage and auditing apply to their payloads; applications can apply it to their own writers |
| Local fact capture/reactions | [EventReactions](../src/Gloaming.EventReactions/README.md) |
| Explicit accepted-change audit | [Auditing](../src/Gloaming.Auditing/README.md) |
| Logical action/result retention | [CommandReceipts](../src/Gloaming.CommandReceipts/README.md) |
| Durable inbox/outbox and selected continuations | [Messaging](../src/Gloaming.Messaging/README.md) |
| Typed evaluation of code, agents and workflows | [Evaluations](../src/Gloaming.Evaluations/README.md), without MAF or EF |
| Native MAF chat history and workflow checkpoints | [Agents](../src/Gloaming.Agents/README.md), persisted in the module's own EF context |
| Ordered visible conversation entries | [Conversations](../src/Gloaming.Conversations/README.md), independent of Agents and MAF |

These three AI families change no module structure, and the other families gain no AI
dependency.

## Integration obligations

Bind registrations and model/save configuration to the same typed context. Register each capability
its model declares, which also installs the save coordinator on the options the container builds.
Options you build by hand need `ConfigureGloamingCapabilities<TContext>(provider)`. Without the save
coordinator no Gloaming guard runs, and
[saves succeed without an error](../src/Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks). For every selected capability, account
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

[Wholesale](../samples/Wholesale/README.md) shows native
composition across Access, Sales and Inventory. Use its wiring and proof boundaries as examples;
application users, grants, stock rules, SQL roles and exact module graph are its own policy.
