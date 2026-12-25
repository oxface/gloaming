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

Gloaming writes its own rows with SQL, at once, on the transaction the caller passes. An EF
application passes its context's transaction, and a Dapper application its own. No row written with
SQL waits for a later save. There are two variations:

- Database triggers capture each new entry of the committed feed, in the transaction that appends the
  event ([0028](0028-committed-feed-and-projection-generations.md)).
- A few operations [own their transaction](#operations-that-own-a-transaction).

A capability writes through EF only when its rows are part of the consumer's EF model, so that the
consumer defines, maps or queries them as entities, and EF can express every statement it needs. These
are audit entries, events with their inline state, agent history and checkpoints, and conversation
transcripts. Audit entries and events are staged on the caller's context for the caller's save. The
agent and conversation stores save their row at once, through a context of their own on the caller's
connection and in its current transaction. Without one, the conversation store refuses to write and the
agent stores commit each write by itself ([0031](0031-native-agent-persistence.md)).

One operation never uses both writers for Gloaming's rows. A library operation saves a consumer's
context only where that save is what the caller asked for: a rebuild, a projection turn of the EF
runner, or an inbox handler derived from the EF base class.

### Operations that own a transaction

An operation begins a transaction itself only when it needs several, or when it is the whole
operation. The list is complete, and a new owner is a decision that changes it:

| Operation | Connection | Transaction |
| --- | --- | --- |
| Outbox dispatch, `DispatchNextAsync` ([0050](0050-messaging-storage-seam.md#transactions-and-connections-come-from-the-caller)) | An open one that the caller passes, without a transaction | Commits short ones: the claim and, for a claimed message, its completion or recorded failure. |
| The inbox worker of `Gloaming.Messaging.Hosting` | From the transaction source that the consumer registers | One for each attempt, begun and committed through that source. |
| The EF projection runner, `ProjectNextAsync` and `ActivateAsync` ([0028](0028-committed-feed-and-projection-generations.md)) | Of the context in a fresh scope | One for each call. It commits only an applied turn or a completed activation. |
| Aggregate regeneration, `RegenerateAsync` ([0005](0005-aggregate-writes-and-rebuilding.md#regeneration-execution)) | Of the context in a fresh scope | One for each attempt. It commits only a completed rebuild, which writes its rows through EF. |
| Row security deployment, `TenantRowSecurityInventory.ApplyAsync` ([0041](0041-postgres-tenant-row-security-scope.md)) | Of the context that the caller passes | The context's current one, which the caller commits, or else one of its own. |
| Row security verification, `TenantRowSecurityInventory.VerifyAsync` ([0041](0041-postgres-tenant-row-security-scope.md)) | One it opens and closes as the runtime login, from a connection string or data source | At most two, always rolled back. |
| Storage verification, `VerifyGloamingStorageAsync` and the storage packages' own methods for one table ([0052](0052-storage-verification.md)) | An open one that the caller passes | One for each comparison of a table and at most two for each context's row security, always rolled back. |

The EF projection runner, regeneration and the EF adapter's inbox transaction source require the
context's connection to be closed: an open one can hold a transaction begun as SQL text, which EF
doesn't know of. The dispatcher refuses a passed connection that has a transaction, also one begun
as SQL text ([0050](0050-messaging-storage-seam.md#transactions-and-connections-come-from-the-caller)).

Row security deployment refuses an ambient `System.Transactions` transaction, and reports a commit
of its own that is not confirmed as `TenantRlsCommitNotConfirmedException`
([0041](0041-postgres-tenant-row-security-scope.md#policy-deployment-from-the-model)).

A write of the agent stores without a current transaction is not in the list: EF commits that one row
with its save.

### The consumer owns the schema

SQL-written tables come as DDL text for a migration that the consumer owns. For the Messaging
tables and the command receipt table, an application with EF can instead use an optional mapping
([Messaging](0050-messaging-storage-seam.md#packages-one-storage-package-per-database-one-thin-ef-adapter),
[command receipts](../../src/Gloaming.CommandReceipts/README.md#schema-deployment-and-result-readers)),
so that its EF migrations create and alter them. The mappings for SQLite also need
[`UseSqliteStrictTables()`](../../src/Gloaming.EntityFrameworkCore/Gloaming.EntityFrameworkCore.Sqlite/README.md)
on the context's options and throw without it: one call, which both families share. The DDL text stays
the reference, and a mapping doesn't change who writes the rows. EF-written tables are part of the
consumer's model and migrations. Nothing creates or changes a table at startup. When the consumer asks, a
[storage verification](0052-storage-verification.md) compares a live table with the DDL text, on a
temporary table that it rolls back. Before 1.0 a minor release may change a table without a conversion
for the rows it holds ([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).

### One package per database

Each family's SQL storage has one package per database. A sequence that is the same on every database
is written once, in a neutral base class whose protected steps each database package implements, and
one behaviour suite runs on every database that a capability supports.
[0050](0050-messaging-storage-seam.md#shared-sequences-and-no-provider-interface) has the reasons
against a provider interface and a SQL dialect layer. A capability that writes through EF has one
package for all databases.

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

- An application without EF can use every capability that writes with SQL. It cannot use the packages
  that need EF: auditing; event append, the event history reader, rebuilding and the EF projection
  runner; the capture of local events on save; tenant ownership and the row security package; the
  agent and conversation stores; and the save coordinator and the Messaging adapter, which serve only
  an EF context.
- An EF application's message or command receipt can be written before its business change is saved. The
  caller commits only when every write in the transaction succeeded.
- EF's query filters and command interceptors, and Gloaming's save guards, do not apply to the
  statements of the SQL stores. Database grants and row security do.
- Each further database needs a store for every SQL-written capability it supports.
