# Durable continuations

`Gloaming.Messaging` holds the definitions, the contract `IWorkflow<TStart,TState>` and the rules of
a turn. The [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#workflows),
[SQL Server](../Gloaming.Messaging.SqlServer/README.md#workflows) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md#workflows) packages store the workflow row with SQL
on the caller's transaction. No package needs EF for it; an EF caller passes its context's
transaction.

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

A module registers its outbox and its built definition with the workflow table. The
definition is built once; every scope's runner uses it. Its start, continuation and signal
methods can therefore run concurrently in several scopes, so they must be safe to call that way
and must not capture scoped services:

```csharp
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;

public static StorageTable Workflows { get; } = new("orders", "workflow_instances");

services.AddPostgresWorkflow<OrdersDbContext, StartOrder, OrderState>(
    OrdersDbContext.Workflows,
    new WorkflowBuilder<StartOrder, OrderState>("order", 1, Json)
        .StartWith(Start)
        .OnReply<ReservationReply>("reserved", "stock.reserved", 1, Reserved)
        .OnSignal<RetryReservation>("retry-reservation", Retry)
        .Build());

// The workflow enqueues through the module's registered outbox.
services.AddPostgresOutbox<OrdersDbContext>(OrdersDbContext.Outbox);
```

`OrdersDbContext` is only the key that names the module's outbox; any type works, and the workflow
never resolves it. The module's migration creates both tables from the storage package's text, such
as `PostgresMessagingSchema.CreateWorkflowTableSql(OrdersDbContext.Workflows)`, or from the EF
mapping of its database, such as
[PostgreSQL's](../Gloaming.Messaging.EntityFrameworkCore.Postgres/README.md); nothing creates or
checks them at run time. Definitions of one module can share a table, each with its own workflow
type. A second registration for the same `TStart` and `TState` throws `InvalidOperationException`.
Without dependency injection, construct `PostgresWorkflow<TStore,TStart,TState>` with the table, the
outbox and the definition.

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
var snapshot = await workflow.StartAsync(
    transaction.GetDbTransaction(), new(orderId, admittedTenant), input, token);
await transaction.CommitAsync(token);
```

The turn needs no `SaveChanges`; save before the commit only what your own code changed through the
context. A caller without EF passes its driver's transaction.

The admitted inbox handler calls `HandleReplyAsync(transaction, key, message, token)` with the
delivery's transaction. The turn writes the workflow row and the next outgoing request on it, the
processing step writes inbox completion, and the caller of the step commits them together.
No new workflow worker is registered. Existing outbox workers publish requests, while the
consumer receiver durably admits replies and acknowledges transport only after intake commit.

`WorkflowTurn.WaitForInput(state, continueAt)` persists a pause with status `AwaitingInput`.
`OnSignal<TSignal>` binds typed external input to that named continuation.
`SignalAsync(transaction, key, signal, token)` loads saved state and invokes the **stored** binding with the supplied input.
The mechanism can represent operator recovery or a deliberate pause for human approval; Sales
currently demonstrates compensation retry. The caller owns input admission, authorization and
commit. Retain any input needed later in the consumer state. A returned request receives a
new technical command ID; stable business resource IDs remain in state.

Signals are explicit calls without a durable signal-deduplication receipt: after an ambiguous
commit, read current progress before deciding to retry. `HandleReplyAsync` instead accepts an
admitted incoming envelope and matches its causation to the requested outgoing operation.
Signals are accepted only while `AwaitingInput`, replies only for their pending/retained
operations. No approval UI, assignment system or scheduled input worker is supplied.

`ReadAsync` runs and writes nothing and accepts any isolation. It takes a transaction because
row-level security can read the tenant from a transaction-local setting, and a read without that
setting finds nothing. A snapshot returned by a turn is not evidence of commit. For other queries
read the table with SQL, or map your own read-only type and exclude it from migrations.

## Guaranteed protocol and integration obligations

- One instance has at most one pending request. Its saved continuation binds a stable wire alias,
  schema and exact reply type. No persisted CLR names, reflection discovery or runtime codegen.
- Instance PK is `(WorkflowType, Id)`. IDs are unique within a type **across tenants**; TenantKey
  is optional opaque metadata and part of every lookup and update. It does not authenticate
  callers. Configure consumer admission/RLS separately if needed. Type and tenant follow the
  [shared key rule](../Gloaming.Messaging/README.md#shared-storage-rules) and compare by exact
  spelling on every database. Starting with an ID that another tenant uses throws
  `InvalidOperationException`.
- Equal retained initial input returns current progress without invoking Start again, generating
  business IDs or enqueueing. Different input under the same identity is rejected.
- Requests retain `WorkflowContext.CommandId`, admitted TenantKey and instance correlation.
  Replies match tenant/correlation and requested command causation. Payload routes/serialization,
  producer trust and full business outcome validation belong to the consumer.
- Retained outcomes compare producer, alias, schema and semantic JSON. Object property order,
  delivery ID and trace metadata do not alter a business outcome. Equal older outcomes return
  current progress; conflicting or unrequested outcomes fail. Older refusals cannot replace a
  newer operator retry. Arrays and actual values remain significant.
- State is deserialized for each turn. The returned instruction is checked and the state and ledger
  are serialized before the first write, so a method, instruction or serializer that fails writes
  nothing. Methods must not commit, publish or perform external effects; logging observes attempts
  and may repeat after rollback.
- A turn requires the caller's open transaction, ReadCommitted on PostgreSQL and SQL Server, with
  no ambient `System.Transactions` transaction beside it.
- A turn writes the workflow row first and the request second, both at once. When an operation
  throws, roll the transaction back: the outbox can refuse the request after the row was written.
  Commit only when every write in the transaction succeeded. There is no distributed transaction or
  exactly-once external effect claim.
- The workflow object keeps nothing between calls, so a scope, and an EF context, can run several
  turns or repeat one after a rollback. An EF execution strategy can repeat the operation on the
  same context.
- Each accepted turn increments scalar Version. Competing operations on one workflow run one after
  the other: the later one waits until the open turn's transaction ends, then answers as if it had
  been called after it. An equal start or an equal reply returns the committed progress, a start
  with other input is rejected, and so is a signal the workflow no longer waits for. A reply or
  signal beside an uncommitted start runs once that commits, and finds no workflow if it rolls back.
  When two equal starts compete, the start method can run for both; only the stored one's
  request is sent. The connection's command timeout and any lock timeout of the database bound a
  wait; PostgreSQL sets no lock timeout by default. Each storage package's README says whether
  cancellation ends it.
- A transaction that has started a workflow can deadlock with one that signals or replies to it, if
  the starter then needs something the other holds: a workflow the other has started or taken a turn
  on, or a command receipt. PostgreSQL ends one with error 40P01, SQL Server with 1205. A SQL Server
  victim that was acquiring a receipt gets the receipt store's `InvalidOperationException` instead.
  Roll back and retry with your own policy, or use one workflow per transaction and acquire a
  receipt first.
- `System.Data.DBConcurrencyException` means the turn's own transaction changed the workflow row
  while the method ran.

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

Argument and definition errors use native argument exceptions. An ended transaction, any isolation
other than ReadCommitted on PostgreSQL and SQL Server, changed start input, an ID used under another
tenant, a reply or signal for a workflow that isn't stored, invalid returned instructions and
unavailable operator resumption use InvalidOperationException. Unknown/conflicting replies, a reply
whose payload does not fit its bound type, mismatched metadata, business-validation failure, an
incompatible stored definition version and a stored input, state or operation ledger that can no
longer be read use InvalidDataException. For a stored value the message names the workflow's type
and ID. The inner exception is the JSON reader's and can quote a fragment of the value or payload.
The serializer of a proposed state may throw JsonException. Cancellation and the driver's faults
propagate; rollback is the owning transaction's responsibility.

One [behaviour suite](../tests/Behaviour/Workflow) runs on PostgreSQL, SQL Server and SQLite; the
storage package READMEs list what differs. Consumer migrations own the table. Its check constraints
keep the status, the pending command and the continuation consistent, so the package doesn't check a
stored row's lifecycle again.

The technical JSON operation ledger accommodates the envelope's full 64-level payload depth
plus its own wrappers. Consumer input and state are read back to 64 levels: a definition whose
serializer options write deeper stores the workflow but cannot read it again.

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
- [Sales application](../../../samples/Wholesale/modules/Sales/Sales/ReservationOrders/StockReservationOrders.cs) owns start/read/operator commit; its [reply handler](../../../samples/Wholesale/modules/Sales/Sales/ReservationOrders/StockReservationReplyHandler.cs) retains admission.
- [Workspace consumer](../tests/Behaviour/Workflow/WorkspaceConsumer.cs) owns a different schema, JSON, contracts and business branches.
- [Behaviour tests](../tests/Behaviour/Workflow) run on PostgreSQL, SQL Server and SQLite, and [deployment tests](../tests/MessagingWorkflowDeployment.IntegrationTests) exercise PostgreSQL composition and compatible consumer replacement.
