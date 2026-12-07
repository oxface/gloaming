# Package compatibility

Gloaming packages target .NET 10. Package selection, application composition and migration
ownership remain with the consumer. Native MAF owns workflow scheduling, request correlation
and checkpoint serialization; consumers compose their own native graphs.

## Pre-1.0 versions

The first public release is 0.1.0. The 0.x line is under active development: minor releases
may change public interfaces or supported native dependencies. Patch releases are intended
for compatible repairs. Review the component changelog and migration notes for every upgrade;
pin exact package versions and retain dependency locks. Version 0.1.0 starts a public baseline;
it does not claim compatibility with unpublished 1.0.0 development snapshots. Consumers of
those snapshots must explicitly select the new package train. CLR AssemblyVersion remains
1.0.0.0 for the reasons below; it does not promise product maturity.

## Dependency baseline

| Dependency | Repository pin and package-proof baseline |
| --- | --- |
| .NET SDK / target | SDK 10.0.404 with patch roll-forward / net10.0 |
| MAF AI, Abstractions and Workflows | 1.28.0 |
| EF Core and Relational | 10.0.15 |
| Npgsql EF / Npgsql | 10.0.3 |
| Microsoft AI Evaluation / Reporting | 10.11.0 |
| PostgreSQL provider proofs | 18.6 |

The [central pins](../Directory.Packages.props) and [SDK selection](../global.json) define
the exact inputs. Support for other dependency/provider combinations requires their own
proofs. A source pin or successful build alone does not certify native persisted data.
The [package verifier](../eng/release/README.md) records the selected version, source revision,
executed consumer profiles. Hosted acceptance is a separate verification.

Sibling dependencies use the SDK's ordinary minimum-version metadata, without an artificial
exact train or upper bound. Consumers pin selected roots and retain locks. The release proofs
require every resolved Gloaming dependency to equal the reviewed package-train version;
mixed trains are not certified by those results. Package SemVer is independent of MAF and
of application product versions. Dependency minima are resolution constraints, not a promise
that arbitrary future versions or native formats are compatible.

## Four separate obligations

| Obligation | Review and consumer responsibility |
| --- | --- |
| Public interfaces | Separately compiled consumers must build and execute against the selected archives. Record removed or breaking interfaces in the release's change notes. |
| Native checkpoints | Restore unchanged owned fixtures with the same graph/executor/agent/port identities, closed message types, state scopes/keys and serializer metadata. Native MAF version changes require restoration evidence. |
| Stored payloads | Keep retained readers for application envelopes, visible transcript payloads, audit details and native messages. Gloaming does not choose business payload schemas or convert native formats. |
| EF mappings | Review native final models and migration SQL, provider behavior, save enforcement, runtime grants and atomic rollback. Consumers retain and deploy their migrations. |

Library assemblies retain `AssemblyVersion` **1.0.0.0** for this compatible package line.
Package/File/Informational versions remain separate; informational metadata identifies the
selected package version and full source revision. The package proof reads actual assembly
metadata and matches portable symbols to each DLL. An assembly-identity change requires a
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
silent retry or alternative graph is supplied. Native format support remains bounded by the
retained fixtures actually executed. Caller rollback/context disposal, cooperative cancellation,
uncertain commits and model/tool effects require the documented operation lifecycle.

## Retained consumer baseline

The local snapshot `1.0.0-local.1793799717115.g3b793e78` used source
`0a48dc9b2bafb16e229cf6912f40681ebd682ab9` plus the retained repair committed as
`f7a998ae352542b8cddb858e7a167178e0e4acd2`. That repair already covers relational inline
complex ownership; consumers retaining it must not treat the repair as a newly introduced
mapping change. Its MAF/EF baseline was 1.26.0 / 10.0.13. The dependency upgrades in the table
require native fixture and provider verification even where Gloaming implementation source
is unchanged. Preserve original fixtures; regenerate them only for a separately reviewed new
application contract, never to conceal an incompatible reader.

Upgrading from that snapshot also changes behavior. Messages and contribution values deeper
than 64 JSON containers are rejected before durable staging
([durable JSON depth](adr/0034-durable-json-depth.md)); no data rewrite or schema migration is
supplied. Evaluation gates reject a missing native StringMetric value even when its
interpretation reports success. MAF 1.28.0 obsoletes
`WorkflowTelemetryOptions.EnableSensitiveData`, so consumers that use it with warnings as
errors must review that native diagnostic. Update exact package versions, feed configuration,
locks, adoption metadata and documentation together.

Library proofs cover their documented mechanisms. Final application acceptance includes the
consumer's own model/migration comparison, restricted-role enforcement, payload readers,
native recovery, audit/delivery/inference behavior and affected user journeys against the
actual delivered hosted version. Local package evidence cannot certify a later hosted release.
