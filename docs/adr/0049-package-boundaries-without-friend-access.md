# 0049: Package boundaries without friend access

Date: 2026-12-12. Status: Implemented.

## Context

Gloaming packages share code: storage packages derive the messaging core's dispatch and
processing sequences ([0050](0050-messaging-storage-seam.md)), a
row-security provider reads which entity mappings tenant ownership supports
([0041](0041-postgres-tenant-row-security-scope.md)), and three packages keep their retained
records under one partition rule ([0031](0031-native-agent-persistence.md)). Without a public
contract, such code can be shared in two ways. A package can read a sibling's internal members
when the sibling grants it `InternalsVisibleTo`, which is called _friend access_. Or each package
can keep its own copy, through linked `Compile` items or a duplicated file.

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
  check would refuse only some of those installs, because a newer direct reference to the grantor
  raises only NuGet's `NU1608` warning; Gloaming instead requires
  [one Gloaming version](../compatibility.md#one-gloaming-version), kept by the consumer. A
  public member changes in review and in the release notes, and an incompatible change carries
  a breaking-change entry.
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

Packages share no source and keep no copies: no linked `Compile` items and no duplicated files,
because two copies of one rule drift and a fix must find every copy. The exception is a helper of
a few lines that needs no shared concept, because it deals only with the database, broker or driver,
such as quoting an identifier or reporting a statement that the caller cancelled as a cancellation.
Any package that needs one may repeat it as non-public code.

The architecture test `InternalsVisibleTo_InEveryShippingPackage_NamesOnlyItsFamilysTestAssemblies`
([PackageDependencyTests](../../tests/Architecture.Tests/PackageDependencyTests.cs)) reads every
grant from each package's project file and from its compiled assembly, which also carries
source attributes and grants added by imports. It accepts no other grant.

### Package layers

A package is a core, a utility, an adapter or a vendor package. The
[library design conventions](../conventions/library-design.md#package-layers) define the four.

- **Contracts and neutral code share one core package.** A separate `.Abstractions` package pays off
  when somebody implements the contracts without wanting the core. Gloaming's cores bring no driver,
  EF Core or host, so the split would save a consumer no such dependency, and the storage bases are
  [not a supported extension point](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface).
  It would add a second package ID to each family that has a core.
- **EF Core, ASP.NET Core and the generic host are adapters, not vendors.** They are frameworks that
  the application already has. EF Core is independent of the database: one EF package can serve several
  databases, and a database package can work without EF.
- **No package exists only to register others.** One call for everything would have to reference every
  family or decide which workers a host runs. Both would make Gloaming a framework.

### Current uses

| Shared code | Public owner |
| --- | --- |
| Outbox dispatch and inbox processing ([0050](0050-messaging-storage-seam.md)) | The abstract `OutboxDispatcher<TStore>` and `InboxProcessor<TStore>` in `Gloaming.Messaging`, with the record types their protected steps exchange. The PostgreSQL, SQL Server and SQLite storage packages derive them; the attempt instrumentation ([0012](0012-durable-diagnostic-context-and-native-telemetry.md)) moved inside `Gloaming.Messaging` and is internal, used only by the bases. |
| Which entity mappings tenant ownership supports | The `SupportsTenantOwnership()` model metadata extension in `Gloaming.Tenancy.EntityFrameworkCore`, which providers read from the EF model as EF providers read model metadata through public extensions. The PostgreSQL row-security package uses it. |
| The check that a context's current transaction is still open | `CallerTransaction.FindOpen` in `Gloaming.EntityFrameworkCore`, namespace `Gloaming.EntityFrameworkCore.CapabilityAuthoring`, which the EF packages of auditing, conversations, agent history, agent checkpoints, event reactions, event sourcing, Messaging and tenant row security call. |
| The report of a caller's cancellation of an EF call | `CallerCancellation` in `Gloaming.EntityFrameworkCore`, namespace `Gloaming.EntityFrameworkCore.CapabilityAuthoring`, which the EF packages of conversations, agent history, agent checkpoints, event sourcing and Messaging call. |
| The `STRICT` tables of the SQLite mappings in EF migrations | `Gloaming.EntityFrameworkCore.Sqlite`, which the SQLite mapping packages of Messaging and CommandReceipts reference: `UseSqliteStrictTables()` for the application and, in its `CapabilityAuthoring` namespace, `HasSqliteStrictTable()` for the mapping packages. It is a mechanism, not a helper of a few lines, so neither family keeps a copy. |
| The storage-key bound and retained-record save rules of agent history, agent checkpoints and conversation transcripts ([0031](0031-native-agent-persistence.md)) | `PartitionedRecords` and `IPartitionedRecord` in `Gloaming.EntityFrameworkCore`, namespace `Gloaming.EntityFrameworkCore.CapabilityAuthoring`, which all three packages reference for their mappings; the one registration, `AddPartitionedRecordsSaveGuard`, ships beside them in `Gloaming.EntityFrameworkCore`. |
| The comparison of live storage with what a version needs ([0052](0052-storage-verification.md)) | `IStorageVerification`, `StorageVerifications` and the abstract `TableVerification` in `Gloaming.StorageVerification`, and one class that reads the catalog in each of `Gloaming.StorageVerification.Postgres`, `.SqlServer` and `.Sqlite`, all in `StorageAuthoring` namespaces. The Messaging and CommandReceipts package of each database uses the package of that database; the PostgreSQL row-security package uses only the neutral one. |

### Considered options

- **Reviewed friend access.** OpenTelemetry .NET uses it among the core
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
and later providers and consumers can use the same rule. Gloaming's public surface includes the
mechanisms above; each is kept minimal and reviewed like any public API, and changing it
later is a public, versioned change.

Without friend access, a mixed install cannot bind one package to a sibling's internals
from another release. Mixed Gloaming versions remain unsupported, and the consumer keeps every
Gloaming package on one version ([one Gloaming version](../compatibility.md#one-gloaming-version)).
