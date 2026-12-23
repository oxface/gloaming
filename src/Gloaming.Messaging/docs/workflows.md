# Durable continuations

The optional `Gloaming.Messaging.Workflows.EntityFrameworkCore` package supplies definitions
and native EF execution together, in the `Gloaming.Messaging.Workflows` and
`Gloaming.Messaging.Workflows.EntityFrameworkCore` namespaces. The storage-neutral contracts
`IWorkflow<TStart,TState>`, `WorkflowKey`, `WorkflowSnapshot<TState>` and `WorkflowStatus` are
in `Gloaming.Messaging`, in the same `Gloaming.Messaging.Workflows` namespace, so code that only
calls a runner needs no EF reference. Definition-only consumers take the EF dependency;
ordinary messaging/hosting consumers do not depend on this package.

Execute named consumer methods from a stored process. A new reply invokes only its saved
continuation. Start and earlier methods are not replayed. Business branching and compensation
are ordinary C# decisions; there is no graph interpreter, scheduler or workflow worker.

## Module ownership and in-process calls

The business module owns the workflow definition, process state, branching and compensation policy.
The host wires dependencies and delivery. Durable process storage is the same whether the
delivery path uses a broker or invokes a module's public Contract in the same process.

This implementation persists initial input, state, pending command/continuation and requested
operations/retained outcomes. Accepted state changes and the next outgoing request share the owning
native transaction. Inbox processing also commits incoming completion in that transaction. Existing
workers and admitted messages drive recovery; the runner does not resume arbitrary C# call stacks.

A direct call that commits in another module followed by recording the result leaves a crash gap.
Do not perform independently committing module operations inside continuation delegates. A reliable
in-process delivery adapter would need retained intent before calling, stable operation identity,
target-side idempotency/retained results and recoverable reply delivery. No general adapter is supplied
by this package. Shared native transactions through Contracts are a separate atomicity choice, not
an automatic consequence of workflow persistence. Compensation itself is consumer-owned business
behavior and may fail or require an operator; durable state does not guarantee eventual success.

The [local reservation consumer](../../../samples/Wholesale/Worker/Local/README.md)
demonstrates broker-free delivery through public module intake Contracts and existing inbox/outbox
roles. It does not extend workflow execution to arbitrary independently committing direct calls.
Shared native transaction composition has its own atomicity obligations.

## Setup and execution

A module registers its own typed context, existing typed outbox and built definition. The
definition is built once; every scope's runner uses it. Its start, continuation and signal
methods can therefore run concurrently in several scopes, so they must be safe to call that way
and must not capture scoped services:

```csharp
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;

services.AddWorkflow<OrdersDbContext, StartOrder, OrderState>(
    new WorkflowBuilder<StartOrder, OrderState>("order", 1, Json)
        .StartWith(Start)
        .OnReply<ReservationReply>("reserved", "stock.reserved", 1, Reserved)
        .OnSignal<RetryReservation>("retry-reservation", Retry)
        .Build());

// OnModelCreating: schema/table belong to this module. JSONB is an explicit provider choice.
modelBuilder.ConfigureWorkflows("orders", "workflow_instances", "jsonb");

// The runner enqueues through the module's registered outbox, whose table the module's migration
// creates from the PostgreSQL storage package's DDL.
services.AddPostgresOutbox<OrdersDbContext>(OrdersDbContext.Outbox);
services.AddDbContext<OrdersDbContext>(options => options.UseNpgsql(connection));
```

`Start` or a continuation returns one of three typed instructions:

```csharp
static WorkflowTurn<OrderState> Reserved(
    WorkflowContext context, OrderState state, ReservationReply reply)
{
    state.ValidateBusinessReply(reply); // consumer policy

    if (reply.Succeeded)
        return WorkflowTurn.Complete(state with { Status = "reserved" });

    return WorkflowTurn.WaitForInput(
        state with { Status = "refused" }, "retry-reservation");
}

static WorkflowTurn<OrderState> Retry(
    WorkflowContext context, OrderState state, RetryReservation signal) =>
    WorkflowTurn.Request(
        state with { Status = "requested" },
        OutgoingMessage.FromPayload(
            context.CommandId, "stock.reserve", "stock.reserve", 1,
            state.Request, Json,
            tenantKey: context.Key.TenantKey,
            correlationId: context.Key.Id.ToString("D"),
            causationId: context.CauseMessageId?.ToString("D")),
        continueAt: "reserved");
```

Direct starts and operator resumption retain native transaction ownership:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var snapshot = await workflow.StartAsync(new(orderId, admittedTenant), input, token);
await database.SaveChangesAsync(token);
await transaction.CommitAsync(token);
```

The admitted inbox handler, an `EfInboxHandler` on the same context, calls
`HandleReplyAsync(key, message, token)`. The runner inserts the next outgoing request on the
delivery's transaction, the handler base saves the process changes, the processing step writes
inbox completion, and the caller of the step commits them together.
No new workflow worker is registered. Existing outbox workers publish requests, while the
consumer receiver durably admits replies and acknowledges transport only after intake commit.

`WorkflowTurn.WaitForInput(state, continueAt)` persists a pause with status `AwaitingInput`.
`OnSignal<TSignal>` binds typed external input to that named continuation. `SignalAsync(key,
signal, token)` loads saved state and invokes the **stored** binding with the supplied input.
The mechanism can represent operator recovery or a deliberate pause for human approval; Sales
currently demonstrates compensation retry. The caller owns input admission, authorization and
save/commit. Retain any input needed later in the consumer state. A returned request receives a
new technical command ID; stable business resource IDs remain in state.

Signals are explicit calls without a durable signal-deduplication receipt: after an ambiguous
commit, read current progress before deciding to retry. `HandleReplyAsync` instead accepts an
admitted incoming envelope and matches its causation to the requested outgoing operation.
Signals are accepted only while `AwaitingInput`, replies only for their pending/retained
operations. No approval UI, assignment system or scheduled input worker is supplied.

`ReadAsync` is detached and performs no execution or writes. A returned write snapshot is a
proposal, not evidence of commit. Scalar provided-row fields are available to native EF queries;
portable CLR LINQ queries over the typed JSON state are not supplied.

## Guaranteed protocol and integration obligations

- One instance has at most one pending request. Its saved continuation binds a stable wire alias,
  schema and exact reply type. No persisted CLR names, reflection discovery or runtime codegen.
- Instance PK is `(WorkflowType, Id)`. IDs are unique within a type **across tenants**; TenantKey
  is optional opaque metadata, part of every runner lookup (compared ordinally with the type,
  whatever the column collation) and an original-value concurrency token. It does not
  authenticate callers. Configure consumer admission/RLS separately if needed. On SQL Server,
  types that differ only in case or trailing spaces share the key; see
  [Databases](../Gloaming.Messaging.Workflows.EntityFrameworkCore/README.md#databases).
- Equal retained initial input returns current progress without invoking Start again, generating
  business IDs or enqueueing. Different input under the same identity is rejected.
- Requests retain `WorkflowContext.CommandId`, admitted TenantKey and instance correlation.
  Replies match tenant/correlation and requested command causation. Payload routes/serialization,
  producer trust and full business outcome validation belong to the consumer.
- Retained outcomes compare producer, alias, schema and semantic JSON. Object property order,
  delivery ID and trace metadata do not alter a business outcome. Equal older outcomes return
  current progress; conflicting or unrequested outcomes fail. Older refusals cannot replace a
  newer operator retry. Arrays and actual values remain significant.
- Candidate state is deserialized separately from tracked JSON. The runner validates returned
  instructions and serializes state/ledger before proposing tracked changes or enqueueing.
  A consumer method failure does not mutate the loaded process row. Methods must not save,
  commit, publish or perform external effects; logging observes attempts and may repeat after rollback.
- Writes require a transaction begun through the context, and it must still be open. Begin no
  ambient transaction beside it.
- One accepted turn per instance and context. The runner refuses a process that its context
  already tracks, because after a rollback that row can hold a turn that was never committed.
  Run the next turn, and every retry, in a fresh scope; an EF execution strategy that repeats the
  operation needs a new context for each attempt.
- Each accepted turn increments scalar Version; native optimistic concurrency resolves competing
  writers. The loser discards its context/transaction and retries from fresh committed state.
- A failed `StartAsync`, `HandleReplyAsync` or `SignalAsync` leaves no tracked change. Its request
  insert may have reached the transaction, so roll back, dispose the scope and retry the whole
  operation from fresh committed state.
- EF tracks the process changes; the runner inserts a returned request at once on the
  transaction, before the save. The caller's save and commit, or the inbox handler's save and
  the processing caller's commit, provide atomic persistence; commit only after the save
  succeeded, or the request commits without its process change. There is no distributed
  transaction or exactly-once external effect claim.
- Save the context in the transaction of the turn, with no savepoint and no change to the tracked
  process row in between, and discard the context after a rollback, also one to a savepoint.
  Nothing reports a breach.

Consumer JSON options are copied/frozen and bindings are copied at construction/build. Use
explicit `[JsonRequired]` fields and consumer validation where missing fields would otherwise
become a valid-looking default. No payload/state upcasting or automatic definition migration is
supplied. Incompatible persisted DefinitionVersion fails; deploy an explicit migration or retain
compatible definitions before changing it.

The [deployment guide](workflow-deployments.md) covers keeping a compatible definition, draining,
retained completed rows, delayed replies and practical recovery. Its executable consumer continues
stored rows with a fresh provider per command and kills one turn in a child process before commit;
equal version numbers alone do not certify compatible bindings, JSON or business behavior.

## Errors and limits

Argument and definition errors use native argument exceptions. A missing or ended transaction,
a process the context already tracks, changed start input, invalid returned instructions and
unavailable operator resumption use InvalidOperationException. Unknown/conflicting
replies, mismatched metadata, business-validation failure and incompatible stored
lifecycle/version use InvalidDataException.
Required fields and serializers may throw JsonException. Cancellation and native EF/provider faults
propagate; rollback is the owning transaction's responsibility.

The runner is proven on PostgreSQL, SQL Server and SQLite; the
[package README](../Gloaming.Messaging.Workflows.EntityFrameworkCore/README.md#databases) lists
what differs. The EF package has no database driver dependency and takes an explicit JSON column
type. Consumer migrations own the provided table.

Map the workflow table with `ConfigureWorkflows` and deploy it as mapped. Constructing the runner
opens no connection and doesn't compare the context's mapping with `ConfigureWorkflows`: the
mapping is the consumer's code. Keep the converters `ConfigureWorkflows` declares; they set the
read depths below.

The technical JSON operation ledger accommodates the envelope's full 64-level payload depth
plus its own wrappers. Consumer input and state are read back to 64 levels: a definition whose
serializer options write deeper saves the process but cannot read it again. All three columns
store JSON text in the column type the consumer passes, through converters `ConfigureWorkflows`
declares, so no provider's own `JsonElement` mapping or codec depth applies.

The JSON operation ledger grows with accepted requests and retains outcomes indefinitely. No
throughput, bounded-history or pruning claim is made. One registered definition version is used
per binding. Parallel requests/joins, deadlines, cancellation, scheduled signals, durable operator
commands, graph/replay engines, workflow state upgrades, retention, dashboards and generic
compensation selection are not supplied. Missing replies do not imply business failure. Inbox
retry can compose [consumer-selected inbox dead-letter state/retry](inbox-recovery.md), but no
workflow-specific classification or operator workflow command is supplied. Those require
separate consumer decisions and proofs before runtime expansion.

## Executable references

- [Sales bindings](../../../samples/Wholesale/modules/Sales/Sales/ReservationOrders/ReservationWorkflow.cs) reserve two stock lines and compensate explicitly after refusal.
- [Sales application](../../../samples/Wholesale/modules/Sales/Sales/ReservationOrders/StockReservationOrders.cs) owns start/read/operator save/commit; its [reply handler](../../../samples/Wholesale/modules/Sales/Sales/ReservationOrders/StockReservationReplyHandler.cs) retains admission.
- [Workspace consumer](../tests/WorkflowBehaviour/WorkspaceConsumer.cs) owns a different schema, JSON, contracts and business branches.
- [Behaviour tests](../tests/WorkflowBehaviour) run on PostgreSQL, SQL Server and SQLite, and [deployment tests](../tests/MessagingWorkflowDeployment.IntegrationTests) exercise PostgreSQL composition and compatible consumer replacement.
