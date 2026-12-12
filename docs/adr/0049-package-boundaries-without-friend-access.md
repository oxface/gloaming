# 0049: Package boundaries without friend access

Date: 2026-12-12. Status: Accepted. The architecture test that limits `InternalsVisibleTo` to
each package's own test assemblies is in effect; it lists the one remaining friend pair, for
`MessagingTelemetry`, for removal. `TenantOwnershipShape` is replaced by the public
`SupportsTenantOwnership()` in `Gloaming.Persistence.EntityFrameworkCore`. The public
instrumentation, the public form of the
[0047](0047-shared-staged-participation.md) module and the removal of the recurrence package's
copy of the due-intent transaction check are pending.

## Context

A Gloaming package can read a sibling package's internal members when the sibling grants it
`InternalsVisibleTo`. Two shipped packages grant such _friend access_ on `main`:

- `Gloaming.Messaging` grants `Gloaming.Messaging.EntityFrameworkCore.Postgres` its native
  attempt instrumentation, `MessagingTelemetry`
  ([0012](0012-durable-diagnostic-context-and-native-telemetry.md)). The PostgreSQL inbox
  processor and outbox dispatcher start and complete attempts through it.
- `Gloaming.Persistence.EntityFrameworkCore` grants
  `Gloaming.Persistence.EntityFrameworkCore.Postgres` `TenantOwnershipShape`, the rule for which
  entity mappings tenant ownership supports. The row-security helpers apply it so that they and
  the ownership declaration accept the same tables
  ([0041](0041-postgres-tenant-row-security-scope.md)).

[0047](0047-shared-staged-participation.md) adds a third form for sharing code between packages:
an internal staged-participation module in `Gloaming.EntityFrameworkCore`, reached by seven
capability packages through reviewed grants. Its pilot has not landed.
[0044](0044-json-admission-package.md) also allows a mechanism to be duplicated deliberately.
`Gloaming.Messaging.Recurrence.EntityFrameworkCore.Postgres` carries a copy of the due-intent
transaction check, and the open change that holds each provided Messaging table to its
`Configure` mapping ([#232](https://github.com/oxface/gloaming/pull/232)) adds an internal
model check, `FixedTable`, to `Gloaming.Messaging.EntityFrameworkCore.Postgres` and a copy,
identical apart from its namespace and a note, to the recurrence package.

Friend access between shipped packages has three costs:

- **It hides a real contract.** A grant exists because another package depends on the member.
  That dependency is a contract, but it has no public name, documentation or public API review.
  The next provider or transport, for example another database's row-security provider, cannot
  use it, and neither can a consumer whose own writer or provider needs the same rule.
- **It needs version coupling that Gloaming rejected.** Packages install independently, and
  every Gloaming assembly keeps `AssemblyVersion` 1.0.0.0
  ([0033](0033-compatible-library-assembly-identities.md)). A friend from one release therefore
  binds to its grantor from another. It can fail with `MissingMethodException` or
  `TypeLoadException`, or run the other release's rules. Exact pins and a friend-side release
  check would refuse some of those installs; the
  [first 2026-12-12 amendment of 0047](0047-shared-staged-participation.md#amendment-2026-12-12-one-gloaming-version-without-pins)
  removed both in favor of [one Gloaming version](../compatibility.md#one-gloaming-version)
  kept by the consumer. A public member instead changes in review and in the release notes,
  and an incompatible change carries a breaking-change entry.
- **Outside tests, it is a design smell.** Shared code reached through a grant has no single
  owner: the grantor can't change it freely, and the friend can't rely on it. A test assembly
  is different: it builds from the same commit as its package and is never installed beside
  another release.

## Decision

Shipped packages grant `InternalsVisibleTo` only to their own test assemblies: test projects in
the solution that live in the package's family `tests/` directory. Code that two packages share
takes one of three forms:

1. **Public API in the lowest package that owns the concept.** It is designed and documented for
   capability and provider authors, follows the
   [library design conventions](../conventions/library-design.md), and is reviewed and
   versioned like any other public API.
2. **Moved into the single package that uses it,** when only one package needs it.
3. **Merged packages,** when two packages can't change independently.

Packages share no source and keep no copies. [0044](0044-json-admission-package.md) already
excludes linked `Compile` items; this decision also withdraws its deliberate duplication.

The architecture test `InternalsVisibleToNamesOnlyTestAssemblies`
([PackageDependencyTests](../../tests/Architecture.Tests/PackageDependencyTests.cs)) reads every
grant from each package's project file and from its compiled assembly, which also carries
source attributes and grants added by imports. Until the follow-up changes land, it accepts the
two existing friend pairs listed in `FriendAccessPendingRemoval`. Each follow-up removes its
pair and its entry; an entry whose grant is gone fails the test, and the change that removes
the last pair deletes the list. Nothing is added to it.

### Current uses

| Shared code | Today | Becomes |
| --- | --- | --- |
| `MessagingTelemetry` | Internal in `Gloaming.Messaging`; read by `Gloaming.Messaging.EntityFrameworkCore.Postgres` through friend access. | Public instrumentation in `Gloaming.Messaging` for transports and providers: the `ActivitySource` and `Meter` names, and starting and completing an attempt with its outcome. Span and metric names, attributes and log messages don't change. |
| `TenantOwnershipShape` | Internal in `Gloaming.Persistence.EntityFrameworkCore`; read by its PostgreSQL package through friend access. | A public metadata accessor in `Gloaming.Persistence.EntityFrameworkCore` that providers read from the EF model, as EF providers read model metadata through public extensions. Another row-security provider can use it. |
| `FixedTable` (open change [#232](https://github.com/oxface/gloaming/pull/232)) | Internal in `Gloaming.Messaging.EntityFrameworkCore.Postgres`, with a copy in the recurrence package. | A public check in `Gloaming.Messaging.EntityFrameworkCore.Postgres`, which the recurrence package already references; the copy is deleted. It stays there, not in `Gloaming.EntityFrameworkCore`, because it needs EF Relational, which that package doesn't reference. |
| Staged participation ([0047](0047-shared-staged-participation.md)) | Eight private implementations in seven packages; the recurrence package copies the due-intent transaction check. | A public extension API in `Gloaming.EntityFrameworkCore` for capability authors, adopted in 0047's order ([amendment](0047-shared-staged-participation.md#amendment-2026-12-12-public-extension-api-instead-of-friend-access)). |

Each follow-up change settles its public names and signatures in its own review and shows its
public API difference.

### Considered options

- **Reviewed friend access**, the rule this replaces. OpenTelemetry .NET uses it among the core
  packages it releases together from one repository at one version. In 1.21.0,
  `OpenTelemetry.Api` grants `InternalsVisibleTo` to the provider-builder extensions package,
  the SDK, exporters and the hosting extension. `OpenTelemetry.Api.ProviderBuilderExtensions` in
  turn grants it to the SDK, declarative configuration, exporters and the hosting extension.
  Their dependencies on each other are minimum versions. It is rejected for the three costs
  above.
- **EF Core's `.Internal` namespaces.** EF Core 10.0.16 and
  `Microsoft.EntityFrameworkCore.Relational` grant `InternalsVisibleTo` only to their own test
  assemblies. What a provider needs is public, but some of it sits in `*.Internal` namespaces
  whose documentation says it is not subject to the same compatibility standards as public APIs
  and may change without notice in any release; the EF1001 analyzer warns at each use. The
  relational package and the Npgsql provider use such types from EF Core. Gloaming's own
  row-security migration scaffolding uses the Npgsql provider's: it derives from
  `NpgsqlAnnotationProvider`, which is in a `.Internal` namespace, with EF1001 suppressed.
  Rejected for Gloaming's own packages because it is a weaker contract than option 1: the member
  is public in the binary but unsupported in the documentation, so a provider author can't tell
  what is stable, and a change to it carries no breaking-change entry.
- **Provider-facing public API**, the chosen form. EF Core publishes what providers build on,
  such as `RelationalAnnotationProvider`, `MigrationsSqlGenerator` and model metadata read
  through public extensions like `GetTableName()`. OpenTelemetry's instrumentation libraries,
  released separately from the
  [contrib repository](https://github.com/open-telemetry/opentelemetry-dotnet-contrib), grant
  `InternalsVisibleTo` only to their own test and benchmark assemblies. They build on the
  runtime's `ActivitySource` and `Meter` and on the public API of OpenTelemetry's core packages:
  `OpenTelemetry.Api`, and for ASP.NET Core and HTTP also
  `OpenTelemetry.Api.ProviderBuilderExtensions`, referenced with a `[1.21.0, 2.0.0)` range.

## Consequences

Each shared mechanism gets a public name, documentation and tests in the package that owns it,
and later providers and consumers can use the same rule. Gloaming's public surface grows by the
four mechanisms above; each is kept minimal and reviewed like any public API, and changing it
later is a public, versioned change.

Without friend access, a mixed install can no longer bind one package to a sibling's internals
from another release. Mixed Gloaming versions remain unsupported, and the consumer keeps every
Gloaming package on one version ([one Gloaming version](../compatibility.md#one-gloaming-version)).

This amends [0012](0012-durable-diagnostic-context-and-native-telemetry.md), whose PostgreSQL
assembly uses the internal instrumentation through friend access;
[0044](0044-json-admission-package.md), whose deliberate duplication is withdrawn; and
[0047](0047-shared-staged-participation.md), whose module becomes a public extension API.
