# Gloaming.Messaging.Workflows.EntityFrameworkCore

One optional package for explicit durable-continuation definitions, typed return instructions,
detached snapshots and native EF execution. It supplies a module-owned workflow table with scalar
optimistic concurrency. Dependencies are Messaging and EF Relational. There is no save guard and no
Npgsql, transport or Hosting dependency.

Import `Gloaming.Messaging.Workflows` for definition/turn/snapshot types and
`Gloaming.Messaging.Workflows.EntityFrameworkCore` for native EF setup and execution. This
assembly supplies both namespaces, except the runner contract `IWorkflow<TStart,TState>` and its
`WorkflowKey`, `WorkflowSnapshot<TState>` and `WorkflowStatus`: they are storage-neutral and live
in [Gloaming.Messaging](../Gloaming.Messaging/README.md), in the `Gloaming.Messaging.Workflows`
namespace.

Use `WorkflowBuilder<TStart,TState>` to bind ordinary start/reply/signal methods and stable
wire names. Return `WorkflowTurn.Request`, `WorkflowTurn.Complete` or
`WorkflowTurn.WaitForInput`, which infer the state type. Business
branching, state, compensation, payload meaning and authorization remain consumer code.
Definitions and serializer options are frozen. The runner executes only the saved method;
there is no replay/graph engine, human-assignment model, scheduler or workflow worker.

Register the built definition with `AddWorkflow<TContext,TStart,TState>(definition)`; every
scope's runner shares it, so its methods may run concurrently and must not capture scoped services.
Configure `ConfigureWorkflows(schema, table, jsonColumnType)` in the owning context. The table has
snake_case columns, such as `workflow_type` and `pending_command_id`, and two check constraints
that keep the pending command and the continuation consistent with the status. The runner is proven
on PostgreSQL, SQL Server and SQLite; see [Databases](#databases).

Run each turn in a fresh context: the runner refuses a process that its context already tracks.
Save that context in the transaction of the turn, with no savepoint and no change to the tracked
process row in between, and discard the context after a rollback, also one to a savepoint. Nothing
reports a breach: the request and its process change can then commit apart, and an edit through
`Entry(row)` is stored as it is.

The runner executes only the saved method, retains requested identities/outcomes and enqueues a
returned request through the context's registered `IOutbox<TContext>`, inserting it at once on
the context's current transaction before the caller's save. Direct callers own native
transaction, save and commit; in inbox processing an `EfInboxHandler` saves and the step's
caller commits. Use fresh scopes.

[Complete setup, guarantees, errors, limitations and code samples](../docs/workflows.md).

## Databases

One [behaviour suite](../tests/WorkflowBehaviour) runs on PostgreSQL, SQL Server and SQLite,
through EF's provider for each and that database's Messaging storage package. Pass the column
type the database stores JSON text in, such as `jsonb`, `nvarchar(max)` or `TEXT`. Input and
state are written and read as JSON text, and read back to 64 levels, the admission depth, on
every database; a definition whose serializer writes deeper stores a process it cannot read.

The runner compares the type and tenant of a loaded process ordinally, so a key matches only its
exact spelling, whatever the column's collation. SQL Server ignores trailing spaces in string
equality under every collation, and its default collation also ignores case. There:

- a type or tenant that differs only in case or trailing spaces finds no workflow: `ReadAsync`
  returns null, and a reply or signal throws `InvalidDataException`;
- two types that differ only that way share the primary key `(WorkflowType, Id)`, so starting
  one with the ID of the other's process fails at save with `DbUpdateException`, as reusing an
  ID under another tenant does on every database. Give each type one spelling.

On SQLite, EF's `BeginTransaction` begins `IMMEDIATE`, so while a turn's transaction is open
another writer cannot begin one: it waits up to its connection's default timeout, then fails with
`SQLITE_BUSY`. Competing turns therefore never reach the optimistic concurrency check there; the
[SQLite package](../Gloaming.Messaging.Sqlite/README.md) describes deferred transactions. EF's
SQLite provider ignores the schema passed to `ConfigureWorkflows` and creates the table in the
connection's main database.

## Packaging and consumer responsibilities

Definitions carry this package's EF dependency. Domain decisions and module Contracts
can remain plain C#; compose bindings in the consumer implementation that selects native EF
execution. This package makes no alternate-runner claim.

The [deployment tests](../tests/MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) run
each command with a fresh provider over the same stored rows and exercise consumer reader
compatibility; one child process is killed mid-turn to prove its save rolls back.
