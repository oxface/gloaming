# 0014: Bounded explicit durable continuations

Date: 2026-10-12. Status: Implemented.

## Decision

Provide optional definitions and execution together in Gloaming.Messaging.Workflows.EntityFrameworkCore,
retaining the two public namespaces. Definitions take its EF dependency; ordinary Messaging
remains independent. The runner contract (`IWorkflow<TStart,TState>`, `WorkflowKey`,
`WorkflowSnapshot<TState>`, `WorkflowStatus`) mentions only Messaging envelopes, so it lives in
Gloaming.Messaging under the same `Gloaming.Messaging.Workflows` namespace
([0050](0050-messaging-storage-seam.md)). Execute only a saved, typed continuation method. Do not replay an entry point,
interpret a graph or generate a handler harness. Consumers use ordinary C# for branching and compensation, stable wire names
for reply bindings, and explicit typed signal bindings for external input. Operator recovery
is one consumer use of an input pause; the technical status does not imply business failure.

A provided module-owned process table stores initial input, consumer state and requested
operations/semantic outcomes. Its `(WorkflowType, Id)` primary key is globally unique within a
type across tenants; optional TenantKey is checked on lookups and original-value concurrency.
Scalar Version advances once per accepted turn and arbitrates native competing writers.

The runner allocates request IDs, matches replies, restores detached candidate state, executes
the selected method, tracks the process and inserts the returned outgoing request at once
through the module's `IOutbox` on the same transaction. Direct callers
own save/commit; in inbox processing the EF inbox handler saves and the processing step's caller
commits with completion. Existing outbox
workers deliver requests. No workflow worker or transport dependency is introduced.

There is no save guard. Competing turns are decided by EF's concurrency tokens. The request is
written at once and the process row at the caller's save, so the caller saves in the transaction of
the turn and discards the context after a rollback. A guard for that rule would protect only
against the consumer's own code, which the
[library test](../conventions/library-design.md#library-test) excludes. The runner refuses a process
that its context already tracks, because an EF retry on the same context would otherwise continue
from a turn that was never committed.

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
