# Durable stock-issue workflow

The same host also runs [two-line reservation saga with compensation](compensating-reservations.md).
Its separate commands and business state support the stock-issue journey below.

WorkflowBroker shares native connection/channel ownership and cleanup through optional
[Gloaming.Messaging.RabbitMQ](../../../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md).
It retains native automatic recovery, separate confirm-enabled command/reply channels and one
intake channel and poller per workflow route. The host selects native timeout/close values,
routing, publication budgets, retrying intake and process policy.

For an independent Sales dispatcher with a database login limited to the existing outbox,
use the optional [restricted dispatch role](sales-outbox-dispatch.md). Inbox processing and
the ordinary combined `run` role keep their composition, on the worker's restricted logins.

The optional [RLS reservation-reply processor](sales-inbox-rls.md) assigns one admitted
Organization to each worker instance, establishes fresh operation contexts automatically and
preserves atomic workflow/outbox/inbox completion with restricted credentials.

The stock-issue journey demonstrates Sales-owned progress across an independently committed Inventory command.
The modules communicate through their versioned Contracts using the existing Gloaming
inbox/outbox. The executable owns transport and hosting. The reservation journey opts into the typed continuation
runner; the stock-issue journey keeps its own business process without that dependency in its usage. No graph/replay
engine or workflow scheduler is supplied.

Sales persists a request and one outgoing command together. Inventory processes that command
in its own transaction, appending stock facts, updating its inline aggregate, recording its
accepted-change audit and queuing a reply. Sales processes the reply in another transaction,
saving progress with inbox completion. There is no transaction spanning both modules.

```mermaid
sequenceDiagram
    participant Caller
    participant Sales
    participant Broker as RabbitMQ
    participant Inventory
    Caller->>Sales: Start(request ID, stock ID, version, quantity, deadline)
    Sales->>Sales: Commit progress + outgoing command
    Sales->>Broker: Publish stable command ID
    Broker->>Inventory: Retain command, commit, acknowledge
    Inventory->>Inventory: Commit decision + outgoing reply + inbox completion
    Inventory->>Broker: Publish outcome
    Broker->>Sales: Retain reply, commit, acknowledge
    Sales->>Sales: Commit progress + inbox completion
```

## Run the executable

Use .NET from `global.json`, PostgreSQL and RabbitMQ. Configure `ConnectionStrings__RabbitMq`
and the worker's two restricted logins, `ConnectionStrings__Sales` and
`ConnectionStrings__Inventory`, in your environment. Separate databases demonstrate that private
persistence is not shared.
`QueuePrefix` selects a deployment's physical queue namespace; the default is `wf1`.
Configure the [admitted Organizations](../../modules/Access/README.md#admitted-organizations),
for example `AdmittedOrganizations__0=wholesale-alpha` and `AdmittedOrganizations__1=wholesale-beta`.
Operator roles select `Organization`, which must be admitted; the default is the first admitted
Organization. They register Sales with `AddSalesOperatorDatabase`, so every Sales transaction
carries that Organization: `start`, `read`, `reserve-order`, `read-order` and
`retry-compensation` also work on Sales storage that the API's HTTP setup initialized, whose
policies cover `sales.command_receipts`, and on storage with the
[reply policies](sales-inbox-rls.md).

Run from the repository root:

```sh
ConnectionStrings__SalesSetup='Host=localhost;Database=sales;Username=postgres;Password=local' \
ConnectionStrings__InventorySetup='Host=localhost;Database=inventory;Username=postgres;Password=local' \
  dotnet run --project samples/Wholesale/Worker -- --role setup
dotnet run --project samples/Wholesale/Worker -- --role seed --StockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd
dotnet run --project samples/Wholesale/Worker -- --role run
```

Of the workflow roles, only setup holds the databases' owner connections. It applies each
module's own migrations, creates five durable workflow queues, then creates the two logins that
`ConnectionStrings__Sales` and `ConnectionStrings__Inventory` name, with the
[declared grants](../WorkerLogins.cs). The owner needs role-creation authority, and the logins
must not exist yet. The other workflow roles (`seed`, `start`, `read`, `reserve-order`,
`read-order`, `retry-compensation` and `run`) refuse any connection string besides those two and
RabbitMQ, then verify that neither login is a superuser or holds more or less than its declared
grants, before any business work. Seed explicitly
opens a new stock position and receives quantity 5, producing version 2. It is a demonstration
seed for a fresh identity, not an idempotent provisioning API. `run` validates the logins and
queues, then hosts the provided outbox and inbox workers for each module, native intake,
and a small Sales deadline poller. Startup never migrates, seeds or creates queues.

In another terminal, submit a request with a deadline of your choosing, then read it:

```sh
dotnet run --project samples/Wholesale/Worker -- --role start --RequestId 384dd028-a593-434d-a625-501c490adff8 --StockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd --ExpectedVersion 2 --Quantity 1 --ReplyDeadline 2030-01-01T00:00:00Z
dotnet run --project samples/Wholesale/Worker -- --role read --RequestId 384dd028-a593-434d-a625-501c490adff8
```

The expected outcome is Issued, recorded stock version 3 and remaining quantity 4. Identical
start retries return the same persisted command identity, even after resolution. Changed inputs
under the same request identity fail. A competing start can raise a native unique-key failure;
retry the identical operation in a fresh scope to observe the winner. Retain the original
request ID and inputs after an ambiguous commit response.

Programmatic consumer usage is direct:

```csharp
var progress = await requests.StartAsync(
    new StartStockIssueRequest(requestId, stockId, observedVersion, quantity, deadline),
    cancellationToken);

var current = await requests.ReadAsync(requestId, cancellationToken);
```

The consumer establishes trusted Organization/actor context first. `AddStockIssueRequests()`
registers the scoped implementation and reply processor; `StartAsync` owns its explicit native
Sales transaction. Reply handlers leave save/completion/commit to the existing inbox processor.
Use a fresh operation scope; discard failed contexts rather than retrying their tracked state.
Reads are native EF queries over persisted Sales state with its Organization filter, without
cross-module queries or automatic repair. Sales references Inventory.Contracts only.

## Progress, identity and deadlines

| State | Meaning |
| --- | --- |
| AwaitingReply | Request and command committed; no accepted outcome observed by Sales. |
| NeedsAttention | Persisted deadline elapsed without an observed reply. Inventory's outcome is still uncertain. |
| Issued | A validated Inventory success reply resolved the request. |
| Declined | A validated Inventory NotFound, Conflict or InsufficientStock reply resolved it. |

Expiry does not mean stock was not issued. The deadline lane makes no remote cancellation,
resubmission or compensation. Valid late replies resolve NeedsAttention. The poller scans at
most 64 rows per admitted Organization per pass; scheduling remains consumer policy. An offline
host finds expired deadlines when restarted.

Request ID is the durable Sales business identity within an Organization. Command MessageId
is the stable Inventory delivery identity. CorrelationId carries request ID; reply CausationId
carries command MessageId. Reply payload MessageId must match its own envelope. These values
match operations, not sender authentication or human authority.

Sales validates producer, Organization, aliases/schema, operation identities and decision
fields. Equivalent replies with different delivery IDs do not repeat progress; conflicting
outcomes, unknown requests and unrelated replies fail without completing the offending inbox
item. Timestamp comparisons use UTC microsecond precision to match PostgreSQL persistence.

Inbox locks protect a delivery row. A separate native EF Version token protects the request
when different deliveries or deadline scans update it. A losing transaction rolls back and
must retry against current state in a fresh scope. The supplied inbox worker already does that;
the deadline poller likewise discards its failed scope. No process-local lock or leader is
required for this bounded transition protocol.

## Transport, diagnostics and limits

The host maps `inventory.issue-stock` and `inventory.stock-issues` logical routes to prefixed
durable queues. Its publishers use independent native channels with confirmation tracking and
mandatory routing. Intake commits before acknowledgement. Sender identity is bound by the
configured lane and checked against metadata; production must enforce corresponding broker
permissions/credentials. Shared demo credentials are not an authenticated producer boundary.

The worker adds the Messaging meter and the Messaging and RabbitMQ activity sources to its
native OpenTelemetry configuration. Transport adapters preserve diagnostic context. The
workflow proofs do not verify telemetry export; the
[Messaging observability guide](../../../../src/Gloaming.Messaging/docs/observability.md) lists
the in-process telemetry proofs.

Malformed or unadmitted envelopes, input that the native inbox cannot store as JSONB/text,
and deliveries that conflict with an existing inbox receipt are negatively acknowledged with
`requeue: false`. A conflict does not change the original receipt. Equivalent replay follows the
same commit-before-acknowledgement path as first intake. Other failures, including an uncertain
commit or acknowledgement, remain eligible for redelivery. If settlement cannot reach the
broker, an unsettled delivery may wait for the channel or connection to close. The sample relies
on native automatic recovery and does not replace a permanently closed channel. A route's
in-flight intake or retry delay does not block another route's poller; the routes still share the
broker connection.
Intake logs identify the configured route and a fixed rejection reason or exception type, not
payloads, delivery headers, exception messages or credentials.

The sample does not provision a dead-letter exchange or queue: with no dead-letter routing,
RabbitMQ discards rejected deliveries. To retain them, provision a dedicated dead-letter exchange
and bound queue and apply a RabbitMQ policy to the source queues before running the worker.
Restrict access and set retention on that queue since it contains original deliveries. Do not
route it automatically back to the source; investigate and correct the cause before any manual
redrive. This is broker-side intake policy, distinct from processing failures after inbox commit,
which continue to use the existing inbox retry policy. The host does not register inbox operator
operations. Queue prefix and producer identity must remain stable across restarts.

The host colocates roles for a small executable journey. Workers can be placed separately as
demonstrated by the worker example; the journey adds no generic host framework, scheduler, saga base class or replica
partitioning. It proves delivery identity and one workflow's semantic idempotency, not exactly
once publication, distributed rollback, arbitrary compensation or ordered global delivery.
Gloaming has no dependency on Sales or Inventory.

## Executable proofs

```sh
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj --no-progress --no-ansi
```

Testcontainers supplies PostgreSQL and RabbitMQ. Use a reachable Docker-compatible socket.
Proofs use separately owned databases, native constraints/triggers for failures and races,
and actual executable children for death/restart.
