# Native agent persistence

Optional .NET 11 integrations with Microsoft Agent Framework (MAF). Existing Gloaming cores gain
no AI dependencies. MAF owns agents, graph execution, native messages, sessions, checkpoint
serialization and external-request correlation. These packages add native EF persistence and
bounded in-process lifecycle helpers; they select no model vendor. Visible transcripts belong to
the independent [Conversations family](../Gloaming.Conversations/README.md), which has no MAF
dependency.

| Package | Responsibility and dependencies |
| --- | --- |
| [Agents.EntityFrameworkCore](Gloaming.Agents.EntityFrameworkCore/README.md) | Native `ChatHistoryProvider`, immutable working-history versions; MAF abstractions, EF Relational and the save coordinator, no workflow dependency. |
| [Agents.Workflows](Gloaming.Agents.Workflows/README.md) | Typed native start/resume helpers and JSON checkpoint-manager construction; MAF Workflows, no EF. |
| [Agents.Workflows.EntityFrameworkCore](Gloaming.Agents.Workflows.EntityFrameworkCore/README.md) | Native `ICheckpointStore<JsonElement>`; MAF Workflows, EF Relational and the save coordinator. |

## Composition and proof

The [independent document-editor consumer](samples/AgentPersistenceDemo/README.md) composes
these packages with the Conversations transcript. It configures one module-owned context/schema
and commits checkpoints, history, visible entries and its business-selected head together. Its
context registers one save guard with the save coordinator. One
[behaviour suite](tests/TestSupport) runs on PostgreSQL
([AgentsPostgres.Tests](tests/AgentsPostgres.Tests/AgentsPostgres.Tests.csproj)), SQLite
and SQL Server, and exercises restoration, branching/isolation, tool protocol, reduction,
checkpoint and history byte budgets, rollback, store writes without a transaction, the refusal of a
store write after its transaction ended underneath EF, tracked-save guards, the unique sequence
index, multiple pending ports and a failed turn's rollback. Turn
failure and cancellation, and each mapping's demand for the save guard, are proved without a
database ([Agents.Tests](tests/Agents.Tests/Agents.Tests.csproj)). Consumer
lock acquisition and sequence collisions between concurrent unlocked appends are proved on
PostgreSQL and SQL Server, database grants on PostgreSQL. A test-owned context with the
[save coordinator](../Gloaming.EntityFrameworkCore/README.md) proves each store's appends,
guard rejections and key bounds.

Consumers own admission, authorship, trusted opaque partition/conversation keys, workflow
definitions/versions, selected heads, model configuration, quotas, schema/migrations and grants.
An AI agent is a native execution component; it is not Gloaming's actor attribution or an
authorization rule. Private model context is not automatically visible history or business audit.

EF mappings avoid provider-specific SQL. PostgreSQL, SQL Server and SQLite are the verified
providers; the [database support table](../../docs/compatibility.md#database-support) states what
each proves and each database's limits, such as SQL Server's case-insensitive default collation
for scope keys. Persist native payloads as text without JSON reordering.
Full snapshots trade storage for exact historical restoration. Retention/pruning, incremental
history, background scheduling, durable hosting, automatic retries and exactly-once external
effects are outside this contract. Data conversions and backfills are not supplied.

See the [compatibility contract](../../docs/compatibility.md) for the pinned MAF and EF versions,
the verified PostgreSQL version, assembly identities and separate native-checkpoint, payload and
mapping obligations.
