# Durable continuations

This guide is for a module whose process sends a request, waits for the reply, and goes on, over hours or
restarts. A workflow stores the process's state and the name of the continuation that goes on from there. A
reply or a signal runs only the handler bound to that name; the start and earlier handlers aren't run again.

Branching and compensation are your C# code. There is no graph, scheduler or workflow worker: the outbox
and inbox carry the requests and replies. The
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md#workflows), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md#workflows) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md#workflows) packages implement `IWorkflow<TStart,TState>`;
each README has the row, the waits and the grants of its database.

## Setup

The module builds its definition once and registers it with the workflow table and the outbox:

```csharp
using Gloaming.Messaging;
using Gloaming.Messaging.Postgres;

services.AddPostgresWorkflow<OrdersDbContext, StartOrder, OrderState>(
    new StorageTable("orders", "workflow_instances"),
    new WorkflowBuilder<StartOrder, OrderState>("order", definitionVersion: 1, json)
        .StartWith(new Start(json))
        .OnReply<ReservationReply>("reserved", "stock.reserved", 1, new Reserved())
        .OnSignal<RetryReservation>("retry-reservation", new Retry(json))
        .Build());

// The workflow enqueues through the module's registered outbox.
services.AddPostgresOutbox<OrdersDbContext>(OrdersDbContext.Outbox);
```

- `OrdersDbContext` is only the [store key](../Gloaming.Messaging/README.md#role-contracts) that names the
  module's outbox.
- Create the workflow table in the module's migration, from the storage package's DDL, such as
  `PostgresMessagingSchema.CreateWorkflowTableSql`, or from its EF mapping. Definitions of one module can
  share a table, each with its own workflow type.
- **Every scope uses the one definition** and the handlers that you gave it, so a handler can run for several
  workflows at once and must be safe to call that way. Its fields may hold what all of them share, such as
  the JSON options here, but no scoped service and nothing about one workflow.
- **Each step is a handler of its own.** Two continuations can take the same reply type with different
  handlers. The builder takes instances: nothing resolves a handler from the container or finds it by type.
- A continuation name belongs to one reply or signal. A repeated name, a second `StartWith` and a `Build`
  without a start throw `InvalidOperationException`, and so does a second registration for the same `TStart`
  and `TState`.
- The builder copies your JSON options. Use `[JsonRequired]` where a missing field would otherwise become a
  default that looks valid.
- Without dependency injection, construct `PostgresWorkflow<TStore,TStart,TState>` with the table, the
  outbox and the definition.

## Write the handlers

A handler implements `IWorkflowStartHandler<TStart,TState>`, `IWorkflowReplyHandler<TState,TReply>` or
`IWorkflowSignalHandler<TState,TSignal>`. Its one method, `Handle`, gets a `WorkflowContext` with the input,
or with the stored state and the reply or signal, and returns what happens next:

| Instruction | Effect |
| --- | --- |
| `WorkflowTurn.Request(state, command, continueAt)` | Enqueues the command and waits for the reply bound to `continueAt`. |
| `WorkflowTurn.WaitForInput(state, continueAt)` | Pauses with the status `AwaitingInput` until the signal bound to `continueAt` arrives. |
| `WorkflowTurn.Complete(state)` | Ends the workflow. |

```csharp
sealed class Reserved : IWorkflowReplyHandler<OrderState, ReservationReply>
{
    public WorkflowTurn<OrderState> Handle(
        WorkflowContext context, OrderState state, ReservationReply reply)
    {
        state.ValidateBusinessReply(reply); // your own rule

        if (reply.Succeeded)
            return WorkflowTurn.Complete(state with { Status = "reserved" });

        return WorkflowTurn.WaitForInput(
            state with { Status = "refused" }, "retry-reservation");
    }
}

sealed class Retry(JsonSerializerOptions json)
    : IWorkflowSignalHandler<OrderState, RetryReservation>
{
    public WorkflowTurn<OrderState> Handle(
        WorkflowContext context, OrderState state, RetryReservation signal) =>
        WorkflowTurn.Request(
            state with { Status = "requested" },
            OutgoingMessage.FromPayload(
                context.CommandId, "stock.reserve", "stock.reserve", 1,
                state.Request, json,
                tenantKey: context.Key.TenantKey,
                correlationId: context.Key.Id.ToString("D"),
                causationId: context.CauseMessageId?.ToString("D")),
            continueAt: "reserved");
}
```

- **A request has fixed identities:** its message ID is `context.CommandId`, its tenant is the workflow's,
  and its correlation ID is the workflow's ID in the format `D`. Another value throws
  `InvalidOperationException`.
- **A handler only decides.** It must not end the transaction, publish, or call something that commits
  elsewhere: a crash after that would lose the result. It can run more than once, because its transaction
  can roll back.
- Every request gets a new command ID. Keep the stable IDs of business resources in the state, with any
  input that a later handler needs.
- An exception that a handler throws reaches the caller unchanged, and the turn writes nothing.

A module in the same process can be called without a broker, as long as its request and its reply still
travel through an outbox and an inbox. [Wholesale's local
delivery](../../../samples/Wholesale/Worker/Local/README.md) does this.

## Start, reply and signal

Each operation runs on your transaction, which you commit:

```csharp
await using var transaction = await database.Database.BeginTransactionAsync(token);
var snapshot = await workflow.StartAsync(
    transaction.GetDbTransaction(), new(orderId, admittedTenant), input, token);
await transaction.CommitAsync(token);
```

A turn needs no `SaveChanges`; save only what your own code changed through the context. A snapshot that a
turn returns proves nothing until the commit.

- **`StartAsync`** with an ID that exists compares the input as JSON. Equal input returns the current
  progress, runs no handler and enqueues nothing. Other input throws `InvalidOperationException`.
- **`HandleReplyAsync(transaction, key, message, token)`** is what your [inbox handler](inbox.md) calls,
  with the delivery's transaction. The workflow row, the next request and the inbox completion then commit
  together.
- **`SignalAsync(transaction, key, signal, token)`** runs the signal handler that the workflow waits at. It
  can stand for an operator's retry or a person's approval. You check and authorize the input; nothing here
  asks for it. **A signal has no identity, so a repeat isn't recognized.** After a commit whose outcome you
  don't know, read the progress before you send it again.
- **`ReadAsync(transaction, key, token)`** returns the progress, or null, and accepts any isolation level.
  It takes a transaction because row-level security can depend on a setting of the transaction. For other
  queries, read the table with SQL, or map a read-only type of your own and exclude it from migrations.

## Guaranteed protocol and integration obligations

**One request at a time.** A workflow has at most one pending request. The table keeps the names that you
gave to continuations and messages, and no CLR type name.

**Identity.** The key is the workflow type and the ID, so an ID is unique within its type **across
tenants**. The tenant key is optional and part of every lookup, but authenticates nobody. Type and tenant
follow the [key rule](../Gloaming.Messaging/README.md#shared-storage-rules) and are compared exactly.
Starting with an ID that another tenant uses throws `InvalidOperationException`.

**Matching a reply.** Its tenant, its correlation ID (the workflow's ID) and its causation ID (the command's
ID) must match, and its message name and version must be those of the binding. Whether the producer may
answer, and whether the outcome makes sense, is your check.

**Repeated replies.** The workflow keeps the outcome of every request. A repeat with the same producer,
name, version and JSON value returns the current progress, also when it answers an older request; its
delivery ID and trace context don't matter. A different outcome for the same request throws
`InvalidDataException`, so a late refusal can't replace the result of a newer retry.

**What a turn writes.** Before the first write, the returned instruction is checked, the state serialized and
the request's payload measured against the outbox's budget. The turn then writes the workflow row, and after
it the request. **When an operation throws, roll the transaction back:** the enqueue can still fail when the
row is already written, for example because the database refuses the insert or the call is cancelled, and a
commit would store a workflow that waits for a request nobody sent. An outbox of your own that doesn't
implement [`Admit`](outbox.md#enqueue) refuses a payload only then, too.

**Competing operations** on one workflow run one after the other. The later one waits until the other's
transaction ends, and then answers as if it had been called after it. When two equal starts compete, the
start handler can run for both, and only the stored one's request is sent. A start whose own handler throws,
or whose turn is refused, for example for a request over the outbox's budget, throws even when another start
is storing the workflow. Repeated with equal input after that one commits, it returns the progress. The
storage package's README says what bounds the wait.

**Deadlocks.** A transaction that has started a workflow can deadlock with one that signals or replies to
it, if the starter then needs something the other holds, such as another workflow or a command receipt.
PostgreSQL ends one with the error 40P01, SQL Server with 1205; a SQL Server victim that was acquiring a
receipt gets the receipt store's `InvalidOperationException` instead. Roll back and retry, or use one
workflow per transaction and acquire a receipt first.

**Repeating a turn.** The workflow object keeps nothing between calls, so an EF execution strategy can
repeat a turn on the same context.

**Isolation.** A turn refuses some isolation levels; the storage package lists them for
[PostgreSQL](../Gloaming.Messaging.Postgres/README.md#transactions-and-isolation), [SQL
Server](../Gloaming.Messaging.SqlServer/README.md#transactions-and-isolation) and
[SQLite](../Gloaming.Messaging.Sqlite/README.md#transactions).

## Errors

| Exception | When |
| --- | --- |
| `InvalidOperationException` | The transaction is refused; other start input; an ID of another tenant, or of a row that the login can't see; no workflow for a reply or signal; a workflow that doesn't wait for this signal; a handler that returned null or an invalid instruction |
| `InvalidDataException` | A reply that answers no request, conflicts with a stored outcome, or doesn't match its binding or type; a stored definition version other than the registered one; stored input, state or operations that can't be read |
| `JsonException` | The input or the new state breaks the [admission rule](../../Gloaming.Json/README.md#admission-rule), for example with more than 64 nested containers; the new state can't be written and read back with your options; or the request's payload is over the outbox's budget |
| `System.Data.DBConcurrencyException` | The turn's own transaction changed the workflow row while the handler ran |

For a stored value that can't be read, the message names the workflow type and ID. **The inner exception can
quote a fragment of the value or the payload**, so mind where you log it.

## Retention

A completed workflow stays in the table, with its state and its operations, until you delete it. Nothing
deletes it by itself, there is no default age, and no hosted worker does it. Call the operation from a
scheduled job of your own, and repeat it while a batch comes back full:

```csharp
int deleted;
do
{
    await using var transaction = await connection.BeginTransactionAsync(token);
    deleted = await PostgresWorkflowRetention.DeleteCompletedBatchAsync(
        transaction, workflowTable, "order", completedBefore, batchSize: 500, token);
    await transaction.CommitAsync(token);
} while (deleted == 500);
```

`SqlServerWorkflowRetention` and `SqliteWorkflowRetention` take the same arguments. For a job that names no
database and no table, register the call with `AddPostgresWorkflowRetention<TStore>(table)`, or its
`AddSqlServer` or `AddSqlite` counterpart, and take `IWorkflowRetention<TStore>`. A store has one such
registration. For a second workflow table, call the static method.

### What it deletes

- A batch takes at most `batchSize` (1 through 1000) workflows of the exact workflow type that completed before
  `completedBefore`, the earliest first, of every tenant and every definition version. PostgreSQL and SQL
  Server skip those that they can't lock. One that completed exactly at the cutoff stays.
- **A workflow that waits for a reply or for input is never deleted,** however old it is.
- The cutoff is compared with `completed_at`, the database's time in the turn that completed the workflow. It is
  empty until then. It is also empty in a row that completed before the table had this column, and such a row
  stays until you set a time in it.
- **A cutoff in the future isn't refused.** It makes every completed workflow of the type eligible for deletion.
- A workflow is one row, which holds its input, state and operations, and no workflow refers to another. So
  nothing of it is left in the table. Outbox messages, inbox receipts and your business rows aren't touched,
  also when they name the workflow's ID.

### What a late repeat does

Until the deletion, a repeat gets the stored progress, however old the workflow is. Afterwards nothing is left to
recognize it by:

| What arrives | What happens |
| --- | --- |
| **A start with the same key** | **The workflow runs again from the start, with new requests,** whether the input is equal or not, and for any tenant |
| A reply to the deleted workflow | `InvalidOperationException`, because no workflow exists. In an inbox handler that is a failed delivery, which is retried until your [failure policy](inbox-recovery.md#consumer-classification-and-stop-policy) dead-letters it. **Without a policy the retries never end** |
| The same reply, after the workflow was started again | `InvalidDataException`, because it answers no request of the new run |
| A signal | `InvalidOperationException`. If the workflow was started again and waits for this signal, the signal runs |
| `ReadAsync` | Null, as for a workflow that never existed |

### Choose the period

Keep a workflow longer than any of these can take:

- **A repeat of its start:** a retry by the caller, a redelivery, or a redrive of a dead letter. When an inbox
  handler starts the workflow, the receipt recognizes the delivery for as long as you keep it, and the workflow
  only after that. So don't count on a receipt that [inbox retention](inbox-retention.md#what-expiry-means)
  deletes earlier.
- **A repeat of a reply,** counted in the same way. It runs nothing, but it fails, and a failed delivery
  is work for somebody. Without a failure policy it is also retried without end.
- The time for which somebody reads the outcome from the workflow. Copy what you need for longer into a business
  row.

Where a second run would do harm at any age, protect the effect itself, for example with a unique business key,
or don't delete workflows of that type.

### Running it

- The result counts the rows deleted in your transaction. On PostgreSQL and SQL Server a batch can skip locked
  workflows and return fewer than `batchSize`, even zero, while eligible ones remain. Commit each batch and
  repeat while the batch is full. After a short batch, try again on the next scheduled run.
- Keep the transaction short and use it for this batch alone. A start, reply or signal for a workflow of an open
  batch waits until the batch ends. See the waits and the grants on
  [PostgreSQL](../Gloaming.Messaging.Postgres/README.md#workflow-retention), [SQL
  Server](../Gloaming.Messaging.SqlServer/README.md#workflow-retention) and
  [SQLite](../Gloaming.Messaging.Sqlite/README.md#pauses-for-other-writers).
- An error or a cancellation throws, and nothing is retried. After a lost commit response, run the job again with
  the same cutoff.
- **Each batch reads every workflow of the type,** because the table has no index on `completed_at`. A smaller
  batch doesn't shorten that read. On SQLite it runs under the write lock, so every other writer waits for it. For
  a large table, add one of your own in your migration, on `workflow_type`, `completed_at` and `id`, filtered to
  `completed_at IS NOT NULL`. The [verification](../../Gloaming.StorageVerification/README.md) accepts it.
- Authorize the call in your own code. EF query filters don't apply; grants and row security do, where the
  database has them.

## Limits

- The stored operations grow with every request and are never pruned while the workflow exists.
- A workflow has no parallel requests, deadlines, cancellation or scheduled signals. A missing reply is not
  a failure: nothing times it out.
- A definition version other than the stored one is refused, and no state is migrated. [Workflow
  deployments](workflow-deployments.md) says how to change a workflow that is running.

[Wholesale's reservation
workflow](../../../samples/Wholesale/modules/Sales/Sales/ReservationOrders/ReservationWorkflow.cs) reserves
two stock lines, releases them after a refusal, and waits for a signal to retry a release that failed.
