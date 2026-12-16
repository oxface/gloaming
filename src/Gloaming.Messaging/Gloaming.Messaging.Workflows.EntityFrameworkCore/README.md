# Gloaming.Messaging.Workflows.EntityFrameworkCore

One optional package for explicit durable-continuation definitions, typed return instructions,
detached snapshots and native EF execution. It supplies a module-owned workflow table, scalar
optimistic concurrency and mandatory native save validation. Dependencies are Messaging,
the EF messaging adapter, Gloaming.EntityFrameworkCore, EF Relational and DI abstractions.
There is no Npgsql, transport or Hosting dependency.

Import `Gloaming.Messaging.Workflows` for definition/turn/snapshot types and
`Gloaming.Messaging.Workflows.EntityFrameworkCore` for native EF setup and execution. This
assembly supplies both namespaces, except the runner contract `IWorkflow<TStart,TState>` and its
`WorkflowKey`, `WorkflowSnapshot<TState>` and `WorkflowStatus`: they are storage-neutral and live
in [Gloaming.Messaging](../Gloaming.Messaging/README.md), in the `Gloaming.Messaging.Workflows`
namespace.

Use `WorkflowBuilder<TStart,TState>` to bind ordinary start/reply/signal methods and stable
wire names. Return `WorkflowTurn<TState>.Request`, `.Complete` or `.WaitForInput`. Business
branching, state, compensation, payload meaning and authorization remain consumer code.
Definitions and serializer options are frozen. The runner executes only the saved method;
there is no replay/graph engine, human-assignment model, scheduler or workflow worker.

Register the built definition with `AddWorkflow<TDbContext,TStart,TState>(definition)`; every
scope's runner shares it, so its methods may run concurrently and must not capture scoped services.
Configure `ConfigureWorkflows(schema, table, jsonColumnType)` in the owning context. It declares
the `workflows` save capability: register `AddWorkflowValidation<TDbContext>()` and install the
[save coordinator](../../Gloaming.EntityFrameworkCore/README.md) with
`ConfigureGloamingCapabilities<TDbContext>(provider)`. It does not register a runner or worker.
Registered async validation awaits native verification reads with the save cancellation token.
PostgreSQL JSONB is the verified provider.
Constructing the runner rejects a context whose workflow table differs from what
`ConfigureWorkflows` maps, with the shared
[provided-table mapping check](../Gloaming.Messaging.EntityFrameworkCore/README.md#provided-table-mapping-check).
Modified process proposals must preserve all observed
original values so native column selection cannot omit part of a proposed turn.
For an unchanged retained process proposal,
validation verifies its stored values in the original transaction; premature acceptance or
missing/changed storage fails. These complete-key reads ignore EF query filters, retain database
permissions/RLS and require SELECT on all mapped process columns. Normal
first saves need no verification read. Repeated saves and false-acceptance saves are supported
with native AcceptAllChanges after a successful false-acceptance save. The first workflow
operation pins the context lease's native transaction, even when it stages nothing, and a failed
operation or save validation fails every later operation and save in that lease. See the full
contract for JSON comparison, transaction ownership and failure disposal.

The runner executes only the saved method, retains requested identities/outcomes and enqueues a
returned request through the context's registered `IOutbox<TDbContext>`, inserting it at once on
the context's current transaction before the caller's save. Direct callers own native
transaction, save and commit; in inbox processing an `EfInboxHandler` saves and the step's
caller commits. Use fresh scopes.

[Complete setup, guarantees, errors, limitations and code samples](../docs/workflows.md).

## Packaging and consumer responsibilities

Definitions carry this package's EF dependency. Domain decisions and module Contracts
can remain plain C#; compose bindings in the consumer implementation that selects native EF
execution. This package makes no alternate-runner claim.

The [deployment tests](../tests/MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) run
each command with a fresh provider over the same stored rows and exercise consumer reader
compatibility; one child process is killed mid-turn to prove its save rolls back.
