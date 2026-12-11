# Package compatibility

Gloaming packages target .NET 10. Package selection, application composition and migration
ownership remain with the consumer. Native MAF owns workflow scheduling, request correlation
and checkpoint serialization; consumers compose their own native graphs.

## Pre-1.0 versions

The first public release is 0.1.0. The 0.x line is under active development: minor releases
may change public interfaces or supported native dependencies. Patch releases are intended
for compatible repairs. Review the component changelog and migration notes for every upgrade;
pin exact package versions and retain dependency locks. Version 0.1.0 starts a public baseline;
it does not claim compatibility with unpublished development snapshots. CLR AssemblyVersion
remains 1.0.0.0 for the reasons below; it does not promise product maturity.

Before 1.0, Gloaming does not guarantee that a release reads data stored by an earlier Gloaming
version. Gloaming-owned stored formats (technical rows, columns, JSON envelopes and ledgers,
lock framing) may change in a minor release without a retained-data fixture, conversion or
repair. Consumers own their migrations and decide whether to migrate, drain or discard such data.

## Dependency baseline

| Dependency | Repository pin and package-smoke baseline |
| --- | --- |
| .NET SDK / target | SDK 10.0.405 with patch roll-forward / net10.0 |
| MAF AI, Abstractions and Workflows | 1.28.0 |
| EF Core and Relational | 10.0.16 |
| Npgsql EF / Npgsql | See the `Npgsql.EntityFrameworkCore.PostgreSQL` and `Npgsql` pins at the release tag |
| Microsoft AI Evaluation / Reporting | See the `Microsoft.Extensions.AI.Evaluation` and `Microsoft.Extensions.AI.Evaluation.Reporting` pins at the release tag |
| PostgreSQL provider proofs | 18.6 |

The [central pins](../Directory.Packages.props) and [SDK selection](../global.json) define
the exact inputs. Support for other dependency/provider combinations requires their own
proofs. A source pin or successful build alone does not certify native persisted data.
The [package smoke](../tests/PackageSmoke/README.md) restores the selected version of every
package from the packed archives. Hosted acceptance is a separate verification.

Sibling dependencies use the SDK's ordinary minimum-version metadata, without an artificial
exact train or upper bound, except between [friend-coupled packages](#friend-coupled-packages).
Consumers pin selected roots and retain locks. The package smoke
restores every Gloaming package at the reviewed package-train version; mixed trains are not
certified by that result. Package SemVer is independent of MAF and
of application product versions. Dependency minima are resolution constraints, not a promise
that arbitrary future versions or native formats are compatible.

### Friend-coupled packages

Two packages use internal members of a sibling through `InternalsVisibleTo`:

| Package | Exact dependency | Internal use |
| --- | --- | --- |
| `Gloaming.Messaging.EntityFrameworkCore.Postgres` | `Gloaming.Messaging` | Messaging trace and metric attempts ([ADR 0012](adr/0012-durable-diagnostic-context-and-native-telemetry.md)) |
| `Gloaming.Persistence.EntityFrameworkCore.Postgres` | `Gloaming.Persistence.EntityFrameworkCore` | The supported tenant-ownership table shape that RLS requires |

Internal members can change in any release, and every Gloaming assembly keeps
`AssemblyVersion` 1.0.0.0, so the runtime binds a friend to any release of its sibling without a
load error. A changed internal signature then fails at first use, and changed internal behavior
runs silently. Each friend package therefore depends directly on the same version of its
sibling, as an exact range. NuGet restore rejects a sibling from another release that requires a
different version (`NU1107`) and a direct reference to an older version (`NU1605`). A direct
reference to a newer version raises only the `NU1608` warning; that combination is unsupported.
Select one Gloaming version for every package you reference.

The [architecture tests](../tests/Architecture.Tests/PackageDependencyTests.cs) list every
friend grant and require the exact dependency for each one, and the package smoke checks the
packed range for every grant in the restored assemblies.

## Four separate obligations

| Obligation | Review and consumer responsibility |
| --- | --- |
| Public interfaces | The package smoke must restore, build and execute against the selected archives. Record removed or breaking interfaces in the release's change notes. |
| Native checkpoints | Restore unchanged owned fixtures with the same graph/executor/agent/port identities, closed message types, state scopes/keys and serializer metadata. Native MAF version changes require restoration evidence. |
| Stored payloads | Keep retained readers for application envelopes, visible transcript payloads, audit details and native messages. Gloaming does not choose business payload schemas or convert native formats. |
| EF mappings | Review native final models and migration SQL, provider behavior, save enforcement, runtime grants and atomic rollback. Consumers retain and deploy their migrations. |

Library assemblies retain `AssemblyVersion` **1.0.0.0** for this compatible package line.
Package/File/Informational versions remain separate; informational metadata identifies the
selected package version and full source revision. The package smoke reads each restored
assembly's identity. An assembly-identity change requires a
separate compatibility decision; changing package versions must not accidentally change
persisted CLR identities. This is not a custom assembly resolver or a promise that native
MAF accepts every historical format. MAF's own assembly versions remain MAF-owned.

Applications must also preserve their own CLR identities independently of product branding
and release versions. Relocating nested prepare/result executors or generic message types
can invalidate a checkpoint even when their short IDs remain unchanged. A compatible
library change does not justify a cosmetic application checkpoint-contract bump.

## Native history and checkpoint guarantees

The [history provider](../src/Gloaming.Agents/Gloaming.Agents.EntityFrameworkCore/README.md)
stores native session state under `gloaming:history:` plus the caller's agent key. Its
`HistoryState` retains a session key and exact immutable snapshot head. Reads include the
partition, conversation, agent, session and selected snapshot; missing references fail.
The [checkpoint store](../src/Gloaming.Agents/Gloaming.Agents.Workflows.EntityFrameworkCore/README.md)
reads the selected partition/conversation/session/checkpoint and retains raw native JSON text.
Neither store falls back to latest history or another partition. Store partition keys grant
no authority; admission and business head selection remain consumer-owned.

The [existing execution helper](../src/Gloaming.Agents/Gloaming.Agents.Workflows/README.md)
matches the pending request ID, declared request/response identities and typed payload before
responding. Native deserialization/restoration failures propagate; no checkpoint conversion,
silent retry or alternative graph is supplied. No retained native checkpoint or history
fixture is executed; data written by earlier MAF or Gloaming versions is not certified. Caller rollback/context disposal, cooperative cancellation,
uncertain commits and model/tool effects require the documented operation lifecycle.

## Upgrades

Review the changelog and apply the migration notes for the version you select. Preserve
original fixtures and verify native readers and provider behavior after dependency updates,
even when the Gloaming implementation is unchanged. Regenerate fixtures only for a separately
reviewed application contract, never to conceal an incompatible reader.

Messages and contribution values are limited to 64 JSON containers
([durable JSON depth](adr/0034-durable-json-depth.md)); no data rewrite is supplied. Message
payloads are also limited to 1 MiB of canonical JSON, counted as PostgreSQL renders the stored
JSONB value ([canonical payload budget](adr/0040-canonical-message-payload-budget.md)). Event
store appends apply the same depth and size limits to event payloads
([event payload admission](adr/0042-event-payload-admission.md)), and audit entries to their
details ([audit details admission](adr/0045-audit-details-admission.md)). `Gloaming.Messaging`,
`Gloaming.EventSourcing.EntityFrameworkCore` and `Gloaming.Auditing.EntityFrameworkCore`
restore [`Gloaming.Json`](../src/Gloaming.Json/README.md) as a dependency; it implements these
limits and does not rewrite stored JSON ([ADR 0044](adr/0044-json-admission-package.md)).
No retained-data migration is supplied before
1.0. Update exact package versions, feed configuration, locks, adoption metadata and
documentation together.

Library proofs cover their documented mechanisms. Final application acceptance includes the
consumer's own model/migration comparison, restricted-role enforcement, payload readers,
native recovery, audit/delivery/inference behavior and affected user journeys against the
actual delivered hosted version. Local package evidence cannot certify a later hosted release.
