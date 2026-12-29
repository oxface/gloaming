# 0049: Package boundaries without friend access

Date: 2026-12-12. Status: Implemented.

## Context

Gloaming packages share code: storage packages derive the messaging core's dispatch and
processing sequences ([0050](0050-messaging-storage-seam.md)), the row-security package reads which entity
mappings tenant ownership supports ([0041](0041-postgres-tenant-row-security-scope.md)), and three packages
keep their records under one partition rule ([0031](0031-native-agent-persistence.md)). Without a public
contract, such code can be shared in two ways. A package can read a sibling's internal members
when the sibling grants it `InternalsVisibleTo`, which is called _friend access_. Or each package
can keep its own copy, through linked `Compile` items or a duplicated file.

Friend access between shipped packages has three costs:

- **It hides a real contract.** Another package depends on the member, but the member has no public name,
  documentation or review. The next provider can't use it, and neither can a consumer who needs the same
  rule.
- **It needs a coupling of versions that Gloaming rejected.** Packages install independently and keep one
  assembly version ([0033](0033-compatible-library-assembly-identities.md)), so a friend from one release
  binds to its grantor from another. It can fail at run time or run the other release's rules. Exact pins
  and a check in the friend would refuse only some of those installs. Gloaming instead requires
  [one Gloaming version](../compatibility.md#one-gloaming-version), which the consumer keeps. A public
  signature change appears in the public API diff.
- **Outside tests, it is a design smell.** Shared code behind a grant has no single owner: the grantor can't
  change it freely, and the friend can't rely on it. A test assembly is different, because it builds from the
  same commit as its package and is never installed beside another release.

## Decision

Shipped packages grant `InternalsVisibleTo` only to the test assemblies of their own family, and an
[architecture test](../../tests/Architecture.Tests/PackageDependencyTests.cs) enforces that. Code that two
packages share takes one of three forms:

1. **Public API in the lowest package that owns the concept.** It is designed and documented for
   capability and provider authors, follows the
   [library design conventions](../conventions/library-design.md), and is reviewed and
   versioned like any other public API.
2. **Moved into the single package that uses it,** when only one package needs it.
3. **Merged packages,** when two packages can't change independently.

Packages share no source and keep no copies, because two copies of one rule drift and a fix must find every
copy. What a package writes for a statement or an EF mapping of its own is no copy where it looks like another
package's, because the two change apart: the command with its SQL text and parameters, the
[quoting](../conventions/library-design.md#raw-sql) of a name or a text, the reading of its rows and of its
database's error codes, the declaration of a column with its type and length, and the mapping of a check. Nor
are the operations, their steps and the registration methods that each database package [keeps as its
own](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface). A rule about the data that
such code applies has one place all the same, such as which columns of a feed's source need a value, how many
bytes a feed's key may have, or that the age of a message is never negative.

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

### Where the shared code is

- **Sequences of storage operations** are abstract bases in the core package of their family
  ([0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface)).
- **What the envelope mappings of the transports share** is in `Gloaming.Messaging`, in the namespace
  `Gloaming.Messaging.TransportAuthoring`: the check of a received envelope, the decoding of a header's text
  and the choice of the trace context to write.
- **What EF packages of several families need** is public in `Gloaming.EntityFrameworkCore`, in the namespace
  `Gloaming.EntityFrameworkCore.CapabilityAuthoring`: the check of the caller's transaction and the join of
  another context to it (`CallerTransaction`), the report of a cancelled EF call and the partition rule. For
  that join it references EF Core Relational.
- **The `STRICT` tables of SQLite mappings** are in `Gloaming.EntityFrameworkCore.Sqlite`.
- **Which mappings tenant ownership supports** is a public extension on the EF model, in
  `Gloaming.Tenancy.EntityFrameworkCore`.
- **What packages of several families need for ADO.NET calls and SQL names** is in the `Gloaming.AdoNet`
  packages. `Gloaming.AdoNet` reports a cancelled call as the caller's cancellation, reads rows with the
  disposal of their reader, and has the check of the caller's transaction (`DriverTransaction`).
  `Gloaming.AdoNet.Postgres` and `Gloaming.AdoNet.SqlServer` have the longest identifier that a database
  keeps (`PostgresIdentifier`, `SqlServerIdentifier`) and the names that a table's DDL text and its EF
  mapping must give a constraint alike.
- **The comparison of live storage** is in the `Gloaming.StorageVerification` packages
  ([0052](0052-storage-verification.md)).

## Considered options

- **Reviewed friend access**, rejected for the three costs above. OpenTelemetry .NET uses it among the core
  packages that it releases together from one repository at one version.
- **Public types in an `.Internal` namespace**, rejected. EF Core has them for its providers and documents
  that they may change without notice. The member is public in the binary but unsupported in the
  documentation, so a provider author can't tell what is stable, and a change carries no breaking-change
  entry.
- **Provider-facing public API**, chosen. EF Core publishes most of what providers build on this way, and
  OpenTelemetry's separately released instrumentation libraries build on public API only.

## Consequences

Each shared mechanism has a public name, documentation and tests in the package that owns it, and later
providers and consumers can use the same rule. Gloaming's public surface is larger by these mechanisms. Each
is kept minimal, and changing it is a public, versioned change.

A mixed install can't bind one package to a sibling's internals from another release. Mixed Gloaming
versions remain unsupported.
