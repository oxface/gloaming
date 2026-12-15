# 0049: Package boundaries without friend access

Date: 2026-12-12. Status: Implemented.

## Context

A Gloaming package can read a sibling package's internal members when the sibling grants it
`InternalsVisibleTo`. Before this decision, two shipped packages granted such _friend access_:
`Gloaming.Messaging` gave its PostgreSQL package the native attempt instrumentation
([0012](0012-durable-diagnostic-context-and-native-telemetry.md)), and
`Gloaming.Persistence.EntityFrameworkCore` gave its PostgreSQL package the rule for which entity
mappings tenant ownership supports ([0041](0041-postgres-tenant-row-security-scope.md)).
[0047](0047-shared-staged-participation.md) planned a third form of sharing: grants from
`Gloaming.EntityFrameworkCore` to seven capability packages for an internal staged-participation
module. [0044](0044-json-admission-package.md) let a package keep its own copy of shared code:
the recurrence package carried a copy of the due-intent transaction check, and the change that
holds each provided
Messaging table to its `Configure` mapping ([#232](https://github.com/oxface/gloaming/pull/232))
drafted a copy of its model check.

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
source attributes and grants added by imports. It accepts no other grant.

### Current uses

| Shared code | Public owner |
| --- | --- |
| Native messaging attempt instrumentation | `MessagingInstrumentation` in `Gloaming.Messaging`, for transports and providers: the `ActivitySource` and `Meter` names, and starting and completing an attempt with its outcome. The PostgreSQL inbox processor and outbox dispatcher use it. |
| Which entity mappings tenant ownership supports | The `SupportsTenantOwnership()` model metadata extension in `Gloaming.Persistence.EntityFrameworkCore`, which providers read from the EF model as EF providers read model metadata through public extensions. The PostgreSQL row-security package uses it. |
| The provided-table model check | `ProvidedTable.RequireMapping<TRecord>` in `Gloaming.Messaging.EntityFrameworkCore`, the provider-neutral package every package with a provided Messaging table references; the PostgreSQL, recurrence and workflow packages call it. It sits there, not in `Gloaming.EntityFrameworkCore`, because it needs EF Relational, which that package doesn't reference. |
| Staged participation ([0047](0047-shared-staged-participation.md)) | The public extension API for capability authors in `Gloaming.EntityFrameworkCore`, namespace `Gloaming.EntityFrameworkCore.CapabilityAuthoring`. |
| The storage-key bound and retained-record save rules of agent history, agent checkpoints and conversation transcripts ([0031](0031-native-agent-persistence.md)) | `PartitionedRecords` in the same namespace, which all three packages reference for their save-coordinator registrations. |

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
  relational package and the Npgsql provider use such types from EF Core. Gloaming's packages
  use none; no package suppresses EF1001.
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

This amends [0012](0012-durable-diagnostic-context-and-native-telemetry.md), whose
instrumentation becomes public; [0044](0044-json-admission-package.md), whose deliberate
duplication is withdrawn; and
[0047](0047-shared-staged-participation.md), whose module becomes a public extension API.
