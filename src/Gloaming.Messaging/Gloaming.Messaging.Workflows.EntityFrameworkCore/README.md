# Gloaming.Messaging.Workflows.EntityFrameworkCore

One optional package for explicit durable-continuation definitions, typed return instructions,
detached snapshots and native EF execution. It supplies a module-owned workflow table, scalar
optimistic concurrency and mandatory native save validation. Dependencies are Messaging,
the existing EF messaging roles, Gloaming.EntityFrameworkCore, EF Relational and DI abstractions.
There is no Npgsql, transport or Hosting dependency.

Import `Gloaming.Messaging.Workflows` for definition/turn/snapshot types and
`Gloaming.Messaging.Workflows.EntityFrameworkCore` for native EF setup and execution. Both
namespaces are supplied by this assembly.

Use `WorkflowBuilder<TStart,TState>` to bind ordinary start/reply/signal methods and stable
wire names. Return `WorkflowTurn<TState>.Request`, `.Complete` or `.WaitForInput`. Business
branching, state, compensation, payload meaning and authorization remain consumer code.
Definitions and serializer options are frozen. The runner executes only the saved method;
there is no replay/graph engine, human-assignment model, scheduler or workflow worker.

Alternatively, use [shared save composition](../../Gloaming.EntityFrameworkCore/README.md):
ConfigureWorkflows declares the workflows requirement. Register AddWorkflowValidation<TDbContext>()
and configure native options with ConfigureGloamingCapabilities<TDbContext>(provider).
This replaces the workflow validator call in overrides; it does not register a runner or worker.
Registered async validation awaits native verification reads with the save cancellation token.

Register the built definition with `AddWorkflow<TDbContext,TStart,TState>(definition)`; every
scope's runner shares it, so its methods may run concurrently and must not capture scoped services.
Configure `ConfigureWorkflows(schema, table, jsonColumnType)` in the owning context, and install
`ValidateWorkflowChanges()` in both native save overrides alongside existing inbox/outbox guards.
PostgreSQL JSONB is the verified provider.
Constructing the runner rejects a context whose workflow table differs from what
`ConfigureWorkflows` maps, with the shared
[provided-table mapping check](../Gloaming.Messaging.EntityFrameworkCore/README.md#provided-table-mapping-check).
The explicit guard remains synchronous. Modified process proposals must preserve all observed
original values so native column selection cannot omit part of a proposed turn.
For an unchanged retained process/request proposal,
validation verifies its stored values in the original transaction; premature acceptance or
missing/changed storage fails. These complete-key reads ignore EF query filters, retain database
permissions/RLS and require SELECT on all mapped columns, including the request payload. Normal
first saves need no verification read. Repeated saves and false-acceptance saves are supported
with native AcceptAllChanges after a successful false-acceptance save. The first workflow
operation pins the context lease's native transaction, even when it stages nothing, and a failed
operation or save validation fails every later operation and save in that lease. See the full
contract for JSON comparison, transaction ownership and failure disposal.

The runner executes only the saved method, retains requested identities/outcomes and enqueues a
returned request through that context's typed outbox. Direct callers own native transaction,
save and commit; the existing inbox processor owns reply-attempt persistence. Use fresh scopes.

[Complete setup, guarantees, errors, limitations and code samples](../docs/workflows.md).

## Packaging and consumer responsibilities

Definitions carry this package's EF dependency. Domain decisions and module Contracts
can remain plain C#; compose bindings in the consumer implementation that selects native EF
execution. This package makes no alternate-runner claim.

The [deployment tests](../tests/MessagingWorkflowDeployment.IntegrationTests/DeploymentTests.cs) continue
stored rows in fresh processes and exercise consumer reader compatibility.
