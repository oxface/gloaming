# Select Gloaming capabilities

These patterns work with native .NET composition. Add a Gloaming capability only where its
documented guarantee removes a technical obligation in the consuming application.
The package README is authoritative for the version in use.

## Package integration

Select published Gloaming packages from NuGet.org and pin the roots the application needs.
Keep dependency locks and check the selected package's target framework, native dependencies
and public contract. Keep application project references inside the application; consume
technical libraries as packages.

### Distribution boundary

[Release operations](https://github.com/oxface/gloaming/blob/main/docs/releases.md) describes
hosted NuGet delivery. Applications own their package pins, locks, migrations and upgrade
acceptance. Use a published version in an application. A folder of candidate packages is only for
testing unpublished changes to Gloaming itself, for example with the
[package smoke consumer](https://github.com/oxface/gloaming/blob/main/tests/PackageSmoke/README.md).

### Read contracts for the adopted version

Start with the README included in the chosen package. Its nuspec repository commit identifies
the corresponding source revision. [`SKILL.md`](../SKILL.md) says how to find the
tag at which to read the source these patterns link to.

For one protected EF/PostgreSQL operation, the [first-module walkthrough](first-module.md)
identifies the selected packages and executable examples.

Choose by requirement; each family's README lists its packages. The
[root README](https://github.com/oxface/gloaming/blob/main/README.md) describes every family.

| Requirement | Family |
| --- | --- |
| Who acts, and on whose behalf | [ActorIdentity](https://github.com/oxface/gloaming/blob/main/src/Gloaming.ActorIdentity/README.md) |
| The selected tenant; tenant ownership and protected saves; optional row security | [Tenancy](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Tenancy/README.md) |
| The save coordinator, which registering a save capability installs: tenant ownership, row security, audit, event reactions, or agent and conversation records | [EntityFrameworkCore](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EntityFrameworkCore/README.md) |
| Event-sourced aggregates | [EventSourcing](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventSourcing/README.md) |
| Stable JSON event names, upcasting and history | [Events](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Events/README.md) |
| Bounded JSON in your own durable columns | [Json](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Json/README.md) |
| Reactions to an event inside the same save | [EventReactions](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EventReactions/README.md) |
| An audit entry for an accepted change | [Auditing](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Auditing/README.md) |
| The original result of an action after a lost response | [CommandReceipts](https://github.com/oxface/gloaming/blob/main/src/Gloaming.CommandReceipts/README.md) |
| Durable messages, scheduled work and workflows | [Messaging](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Messaging/README.md) |
| A check that a deployed database matches the running version | [StorageVerification](https://github.com/oxface/gloaming/blob/main/src/Gloaming.StorageVerification/README.md) |
| Typed evaluation of code, agents and workflows | [Evaluations](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Evaluations/README.md) |
| Stored chat history and checkpoints of Microsoft Agent Framework agents | [Agents](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Agents/README.md) |
| Ordered visible conversation entries | [Conversations](https://github.com/oxface/gloaming/blob/main/src/Gloaming.Conversations/README.md) |

Evaluations, Agents and Conversations do not change the module structure.

## Integration obligations

Bind registrations and model/save configuration to the same typed context. Register each capability
its model declares, which also installs the save coordinator on the options the container builds.
Options you build by hand need `UseGloamingSaveCoordinator<TContext>(provider)`. Without the save
coordinator no Gloaming guard runs, and
[saves succeed without an error](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EntityFrameworkCore/README.md#saves-that-no-guard-checks).
Let each context whose model declares a capability
[install the save coordinator itself](https://github.com/oxface/gloaming/blob/main/src/Gloaming.EntityFrameworkCore/README.md#make-a-missing-registration-fail),
so that such a save fails wherever the options were built. For every selected capability, account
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

[Wholesale](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/README.md) shows how the
libraries work together in one application. Use it to see how a capability is wired and tested. It
is not the structure to copy: its modules, users, grants and stock rules are its own policy, and it
differs from [structure](structure.md) and [data ownership](data-ownership.md) mainly in these
points:

| These patterns | Wholesale |
| --- | --- |
| A finite Migrator applies migrations and creates roles; each module declares its own grants | No Migrator. A setup mode of the API and one of the Worker do this, and the grants are listed in the hosts: [`ApiLogins`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Api/ApiLogins.cs) and [`WorkerLogins`](https://github.com/oxface/gloaming/blob/main/samples/Wholesale/Worker/WorkerLogins.cs) |
| One `IEntityTypeConfiguration<T>` per mapped type, in its feature folder | No such class. Three styles: in the context, in a static mapping class, or in a static method on the mapped type |
| Feature folders, with the context and migrations under `Persistence/` | Feature folders in part. Only Access has `Persistence/`; Sales and Inventory keep the context and `Migrations/` in the project root |
