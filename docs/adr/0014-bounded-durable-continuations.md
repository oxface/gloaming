# 0014: Bounded explicit durable continuations

Date: 2026-10-12. Status: Implemented.

## Decision

Provide the definitions, the contract `IWorkflow<TStart,TState>` and the rules of a turn in
Gloaming.Messaging, and their storage in each database's Messaging package, without EF
([0050](0050-messaging-storage-seam.md)). Execute only a saved, typed continuation method. Do not replay an entry point,
interpret a graph or generate a handler harness. Consumers use ordinary C# for branching and compensation, stable wire names
for reply bindings, and explicit typed signal bindings for external input. Operator recovery
is one consumer use of an input pause; the technical status does not imply business failure.

A provided module-owned process table stores initial input, consumer state and requested
operations/semantic outcomes. Its `(WorkflowType, Id)` primary key is globally unique within a
type across tenants; optional TenantKey is checked on lookups and updates.
Scalar Version advances once per accepted turn.

The runner allocates request IDs, matches replies, restores detached candidate state, executes
the selected method, writes the workflow row and inserts the returned outgoing request at once
through the module's `IOutbox`, all on the caller's transaction. Direct callers
own commit; in inbox processing the processing step's caller
commits with completion. Existing outbox
workers deliver requests. No workflow worker or transport dependency is introduced.

A turn locks its row, so a competing turn waits until the open one's transaction ends and then
answers as a later call does. The row and the request are written on one transaction and nothing is
tracked, so no save can separate them. When an operation throws, the caller rolls the transaction
back; the library sets no savepoint.

## Consequences

The library removes repeated operation bookkeeping and request enqueue mechanics while leaving
business decisions, Contracts, full outcome validation, producer/tenant/actor admission and
transport wiring explicit. One pending request is supported; intervention requires a consumer
operator signal. Technical execution status is separate from business state.

Definitions use a single persisted version; incompatible changes need explicit migration. JSON
operations retain history indefinitely and have no throughput/pruning claim. The runner is
proven on PostgreSQL, SQL Server and SQLite. Parallel joins, scheduling, deadlines,
cancellation, durable operator signal receipts, replay/graph engines and generic compensation
selection remain deferred.

See the [package-local contract](../../src/Gloaming.Messaging/docs/workflows.md) and [deployment guidance](../../src/Gloaming.Messaging/docs/workflow-deployments.md).
