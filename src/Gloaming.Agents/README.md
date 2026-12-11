# Native agent persistence

Optional .NET 10 integrations with Microsoft Agent Framework (MAF) 1.28.0. Existing Gloaming
cores gain no AI dependencies. MAF owns agents, graph execution, native messages, sessions,
checkpoint serialization and external-request correlation. These packages add native EF
persistence and bounded in-process lifecycle helpers; they select no model vendor.

| Package | Responsibility and dependencies |
| --- | --- |
| [Agents.EntityFrameworkCore](Gloaming.Agents.EntityFrameworkCore/README.md) | Native `ChatHistoryProvider`, immutable working-history versions; MAF abstractions, EF Relational and the EF save coordinator, no workflow dependency. |
| [Agents.Workflows](Gloaming.Agents.Workflows/README.md) | Typed native start/resume helpers and JSON checkpoint-manager construction; MAF Workflows, no EF. |
| [Agents.Workflows.EntityFrameworkCore](Gloaming.Agents.Workflows.EntityFrameworkCore/README.md) | Native `ICheckpointStore<JsonElement>`; MAF Workflows, EF Relational and the EF save coordinator. |
| [Conversations.EntityFrameworkCore](../Gloaming.Conversations/Gloaming.Conversations.EntityFrameworkCore/README.md) | Independent visible conversation envelopes; EF Relational and the EF save coordinator, no MAF. |

## Composition and proof

The [independent document-editor consumer](samples/AgentPersistenceDemo/README.md) configures
one module-owned context/schema and commits checkpoints, history, visible entries and its
business-selected head together. Its context calls the three manual save validators. The
[native PostgreSQL tests](tests/AgentPersistence.Tests/AgentPersistence.Tests.csproj)
exercise restoration, branching/isolation, tool protocol, reduction, rollback, database grants,
tracked-save guards, consumer lock acquisition, sequence-index collisions between unlocked
appends, multiple pending ports, failure and cancellation. A test-owned context registers the
same three guards with the [EF save coordinator](../Gloaming.EntityFrameworkCore/README.md)
and proves each store's appends, guard rejections, missing registrations and key bounds there.

Consumers own admission, authorship, trusted opaque partition/conversation keys, workflow
definitions/versions, selected heads, model configuration, quotas, schema/migrations and grants.
An AI agent is a native execution component; it is not Gloaming's actor attribution or an
authorization rule. Private model context is not automatically visible history or business audit.

EF mappings avoid provider-specific SQL. PostgreSQL 18.6 with EF 10.0.16 is the verified provider;
other providers need their own proofs. Persist native payloads as text without JSON reordering.
Full snapshots trade storage for exact historical restoration. Retention/pruning, incremental
history, background scheduling, durable hosting, automatic retries and exactly-once external
effects are outside this contract. Pre-v1 data conversion/backfills are not supplied.

See the [compatibility contract](../../docs/compatibility.md) for supported dependency pins,
assembly identities and separate native-checkpoint, payload and mapping obligations.
