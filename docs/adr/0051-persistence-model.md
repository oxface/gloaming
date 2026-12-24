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
SQL waits for a later save. There are three variations:

- The outbox dispatcher needs several short transactions, so it begins them itself, on a connection
  the caller opened
  ([0050](0050-messaging-storage-seam.md#transactions-and-connections-come-from-the-caller)).
- Database triggers capture each new entry of the committed feed, in the transaction that appends the
  event ([0028](0028-committed-feed-and-projection-generations.md)).
- The optional parts that run a whole operation in a fresh scope begin and commit its transaction
  themselves: the inbox worker, through a source that the consumer registers, the EF projection runner
  and the aggregate regenerator, which writes its rows through EF
  ([0005](0005-aggregate-writes-and-rebuilding.md),
  [0028](0028-committed-feed-and-projection-generations.md)).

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

### The consumer owns the schema

SQL-written tables come as DDL text for a migration that the consumer owns. EF-written tables are part
of the consumer's model and migrations. Nothing creates or changes a table at startup. Before 1.0 a
minor release may change a table without a conversion for the rows it holds
([0037](0037-pre-1.0-distribution.md#retained-data-before-10)).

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
