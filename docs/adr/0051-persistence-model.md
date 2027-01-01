# 0051: Persistence model

Date: 2026-12-24. Status: Implemented.

## Context

Gloaming's capabilities store rows in the consumer's database: messages, command receipts, workflows,
events, audit entries, agent state and conversations. Consumers use EF Core, Dapper or plain ADO.NET,
on PostgreSQL, SQL Server or SQLite.

A row written with SQL is stored at once, while a row that EF tracks waits for a save. An operation
that mixed the two would lose half of its work when the caller commits without saving. So one answer
is needed to who writes, who owns the tables and how a database is added.

## Decision

### SQL leads

Gloaming writes its own rows with SQL, at once, on the transaction the caller passes, or on one that a
listed operation [owns](#operations-that-own-a-transaction). An EF application passes its context's
transaction, and a Dapper application its own. Triggers write the entries of the committed feed, in the
transaction that appends the event ([0028](0028-committed-feed-and-projection-generations.md)). No row
written with SQL waits for a later save.

A capability writes through EF only when its rows are part of the consumer's EF model, so that the
consumer defines, maps or queries them as entities, and EF can express every statement it needs:

- Audit entries, and events with their inline state, are staged on the caller's context for the caller's
  save.
- Agent history, checkpoints and conversation transcripts are saved at once, through a context of the
  store's own on the caller's connection ([0031](0031-native-agent-persistence.md)).

One operation never uses both writers for Gloaming's rows. A library operation saves a consumer's
context only where that save is what the caller asked for: a rebuild, a projection turn of the EF
runner, or an inbox handler derived from the EF base class.

### Operations that own a transaction

An operation begins a transaction itself only when it needs several, or when it is the whole
operation. The list is complete, and a new owner is a decision that changes it:

| Operation | Connection | Transaction |
| --- | --- | --- |
| Outbox dispatch, `DispatchAsync` ([0050](0050-messaging-storage-seam.md#transactions-and-connections-come-from-the-caller)) | An open one that the caller passes, without a transaction | Commits short ones: one claim and, for the claimed messages, the completions and the failures apart. |
| The inbox worker of `Gloaming.Messaging.Hosting` | From the transaction source that the consumer registers | One for each attempt, for one delivery or several, begun and committed through that source. |
| The due-intent worker of `Gloaming.Messaging.Hosting` ([0024](0024-finite-due-intent-handoff.md)) | From the transaction source that the consumer registers | One for each turn of a scope in a round, which releases one batch, also when nothing is due, begun and committed through that source. |
| The recurring-intent worker of `Gloaming.Messaging.Hosting` ([0025](0025-bounded-recurring-intents.md)) | From the transaction source that the consumer registers | One for each turn of a generation in a round, which plans it once, also when nothing is due, begun and committed through that source. |
| The outbox, inbox and due-intent retention workers of `Gloaming.Messaging.Hosting` | From the transaction source that the consumer registers | One for each turn of a route, lane or scope in a round, which deletes one batch, also when nothing is old enough, begun and committed through that source. |
| The EF projection runner, `ProjectNextAsync` and `ActivateAsync` ([0028](0028-committed-feed-and-projection-generations.md)) | Of the context in a fresh scope | One for each attempt, also of the context's own execution strategy. It commits only an applied turn or a completed activation. |
| Aggregate regeneration, `RegenerateAsync` ([0005](0005-aggregate-writes-and-rebuilding.md#regeneration-execution)) | Of the context in a fresh scope | One for each attempt, also of the context's own execution strategy. It commits only a completed rebuild. |
| Row security deployment, `TenantRls.ApplyAsync` ([0041](0041-postgres-tenant-row-security-scope.md#policy-deployment-from-the-model)) | Of the context that the caller passes | The context's current one, which the caller commits, or else one of its own. |
| Row security verification, `TenantRls.VerifyAsync` and `VerifyLaneAsync` ([0041](0041-postgres-tenant-row-security-scope.md#policy-only-tables-and-a-deployed-policy-verifier)) | An open one of the login to verify that the caller passes, without a transaction | At most two, and one for a lane, always rolled back. |
| Storage verification, `VerifyGloamingStorageAsync` and the storage packages' own methods for one table ([0052](0052-storage-verification.md)) | An open one that the caller passes | One for each comparison of a table and at most two for each context's row security, always rolled back. |

The projection runner, regeneration and the EF adapter's inbox transaction source require the context's
connection to be closed, because an open one can hold a transaction begun as SQL text, which EF doesn't know
of. A write of the agent stores without a current transaction is not in the list: EF commits that one row
with its save.

### The consumer owns the schema

Tables that Gloaming writes with SQL come as DDL text for a migration that the consumer owns. For the
Messaging tables and the command receipt table, an application with EF can use an optional mapping instead,
so that its EF migrations create and alter them. The DDL text stays the reference, and a mapping doesn't
change who writes the rows. Tables that are written through EF are part of the consumer's model and
migrations.

Nothing creates or changes a table at startup. When the consumer asks, a
[storage verification](0052-storage-verification.md) compares a live table with the DDL text. A minor
release before 1.0 may change a table without converting its rows
([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).

### One package per database

Each family's SQL storage has one package per database, over shared base classes and one behaviour suite.
[0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface) has the reasons against a
provider interface and a SQL dialect layer. A capability that writes through EF has one package for all
databases.

A package for a further database is added with the first consumer that uses it. It passes the shared
suites, may start with the outbox, the inbox and workflows, and states its gaps under
[database support](../compatibility.md#database-support).

## Rejected alternatives

- **SQL for every capability.** Event append would need its own mapping of the consumer's row types,
  which is a small ORM, and an audit entry could be stored for a change that EF tracked and never
  saved.
- **EF for every capability.** It excludes applications without EF, and a row is stored only if the
  caller remembers to save. Claims, leases and locks need SQL on each database in any case.
- **Tables created at startup.** The running application would need the right to change its schema, and
  a deployment step would be hidden from the consumer.

## Consequences

- An application without EF can use every capability that writes with SQL. Auditing, event append,
  reading event history, rebuilding, the EF projection runner, the capture of local events on save, tenant
  ownership and row security, and the agent and conversation stores need EF.
- An EF application's message or command receipt can be written before its business change is saved. The
  caller commits only when every write in the transaction succeeded.
- EF's query filters and command interceptors, and Gloaming's save guards, do not apply to the
  statements of the SQL stores. Database grants and row security do.
- Each further database needs a store for every SQL-written capability it supports.
