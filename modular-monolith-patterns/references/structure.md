# Application structure

Use module boundaries as the main organization. Each module has two projects: the implementation,
and a Contracts project with what the host and other modules may use. Inside the implementation,
use one folder per feature.

~~~text
<Application>.slnx
global.json
Directory.Build.props
Directory.Packages.props
orchestration/
  local/
    <Application>.Local.AppHost.csproj
src/
  <Application>.Server/
  <Application>.Worker/
  <Application>.Migrator/
  <Application>.ServiceDefaults/
  <Application>.PortalLogin/            cookie, OIDC and antiforgery setup, from the second host on
  Modules/
    Orders/
      <Application>.Orders.Contracts/   operations, inputs, results, messages
      <Application>.Orders/
        PlaceOrder/                     the operation, its rules, the mapping of what it owns
        OrderHistory/
        Persistence/                    the DbContext
          Migrations/
        OrdersModule.cs                 registration and setup entry points
    Stock/
      <Application>.Stock.Contracts/
      <Application>.Stock/
  portals/                              browser stack
    shop/                               a browser application
    staff/
    <Application>.Staff.Server/         a host added for the staff portal only
  packages/                             browser stack: frontend code that portals share
tests/
  <Application>.ArchitectureTests/
  <Application>.IntegrationTests/
docs/
  architecture.md
~~~

`src/` holds everything the application ships. AppHosts, tests, `eng/` and `docs/` stay outside it.

Create folders when they contain implementation. Worker and service-default projects have
their selected lifecycle responsibilities; document or omit an unnecessary host rather than
inventing recurring jobs. Existing repositories may use a different layout while keeping the
same ownership boundaries.
Add `orchestration/e2e`, `orchestration/shared` and a publishing AppHost only when used.
Add `<Application>.PortalLogin` only when
[two hosts share it](portals.md#share-login-code-between-hosts).
The [browser stack profile](dotnet-react-vite.md) adds `src/portals/` and private workspace
packages in `src/packages/` for its frontend, and `eng/` helpers at the root for its verification
tools.

## Where hosts go

`<Application>.Server` stays directly in `src/`, also while it serves only one portal. The
[trust boundary](portals.md#one-backend-host-per-trust-boundary) decides whether a second host
exists. A host added for one portal sits in `src/portals/`, beside that portal's folder, never
around it or inside it. It moves to `src/` if another portal joins its boundary. All other hosts,
and `<Application>.PortalLogin`, stay directly in `src/`.

## Feature folders

A feature folder holds what changes together: the operation, its rules and its mapping. Name it
after the business operation or the aggregate, not after a technical kind such as `Services`. An
aggregate that several operations use gets a folder of its own.

Keep each native `IEntityTypeConfiguration<T>` mapping in the module, in its feature folder;
migrations stay under `Persistence/Migrations/`.

Everything in the implementation project is `internal` unless a host needs it.

## Dependencies

- Contracts exposes business operations, inputs and results. An input or result is data: it may
  declare its [shape](libraries.md#validate-input-at-the-edge), but checks no business rule. Keep
  types that do, EF rows, DbContexts, event-store internals and implementation DTOs inside the
  module implementation.
- A module implementation references its Contracts, selected technical libraries and another
  module's Contracts when needed. It does not reference another module implementation.
- Server/Worker composition roots reference implementations to register native services.
  Business endpoints and cross-module calls use Contracts.
- Migrator invokes explicit module setup entry points for their migrations and grants.
  AppHost references executable hosts for local orchestration.
- Business modules have no dependency on Server, Worker, Migrator, AppHost or Aspire.
- Domain objects contain their own invariants. State-stored aggregates need no shared domain
  base. Event-sourced aggregates may select Gloaming bookkeeping without moving rules into it.

Use names from the target application.

## Module map

Declare which modules each module may use, as a table in the architecture tests. The application's
architecture page links to it.

```csharp
// Which other modules a module may use. A module without a row may use none.
private static readonly (string Module, string Uses)[] ModuleMap =
[
    ("Orders", "Stock"),
    ("Billing", "Orders"),
];
```

A module is its implementation and its Contracts together. One Contracts project may reference
another; that counts as a dependency like any other. The modules must not form a cycle, directly
or through a third module.

Test the map, so that a new dependency is a decision someone sees in review. The test fails for:

- a reference that the map does not list;
- a map entry that no reference uses;
- a cycle, in the map or in the references;
- a project reference to another module's implementation instead of its Contracts.

[`SampleModuleBoundaryTests`](https://github.com/oxface/gloaming/blob/main/tests/Architecture.Tests/SampleModuleBoundaryTests.cs)
is a compiled example of all four. It reads the references declared in the project files and those
in the compiled assemblies, because each shows some that the other misses. It finds the projects by
their folder, so a module project outside the modules folder is not checked.

### Break a cycle

Two modules that use each other can only be understood, changed and extracted together. Choose by
the reason for the second direction:

| Reason | Change |
| --- | --- |
| Both modules need the same concept | Move it to the module that owns it; the other uses that module's Contracts |
| One module tells the other that something happened | Send an event instead of calling. Its type belongs to the sender's Contracts, so only the receiver depends on the sender ([messaging](messaging.md)) |
| A screen or an operation combines both | Compose it in the host, which calls both Contracts |
| The two always change together | Merge them into one module |

For example, Orders asks Stock for availability, and Stock calls Orders when goods arrive. If Stock
publishes the arrival and Orders receives it, only Orders depends on Stock.

## Record the result

The target architecture document links to the module map and lists each module's aggregate roots,
persistence mode, schema/database, connection/credential roles, public Contracts and transaction
owner. [Data ownership](data-ownership.md) says how to choose the schemas and roles.
It also records chosen hosts, identity/tenant admission and any durable delivery boundary.
Keep library API details in their owning library contracts.
