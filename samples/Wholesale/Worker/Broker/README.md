# Broker workflows

The broker transport runs two Sales and Inventory workflows over RabbitMQ: the stock-issue
request below, where Sales tracks one Inventory stock issue against a deadline, and the
[two-line reservation saga](compensating-reservations.md). Each module commits its own state with
its [outbox and inbox](../../../../src/Gloaming.Messaging/README.md) rows in its own database; no
transaction spans both modules. [WorkflowBroker](WorkflowBroker.cs) owns the RabbitMQ connection
through [Gloaming.Messaging.RabbitMQ](../../../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md).

| Role | Purpose |
| --- | --- |
| `setup` | Applies the Sales and Inventory migrations, declares the five durable queues and creates the worker's two logins. |
| `seed` | Opens a new stock position and receives 5 units, leaving version 2. |
| `run` | Checks the logins and queues, then hosts the outbox, inbox and intake workers and the deadline poller. |
| `start`, `read` | Start or read a stock-issue request. |
| `reserve-order`, `read-order`, `retry-compensation` | Operate the [reservation saga](compensating-reservations.md). |
| `setup-sales-dispatch`, `dispatch-sales`, `inspect-sales-outbox` | [Restricted Sales outbox dispatch](sales-outbox-dispatch.md). |
| `setup-sales-replies`, `process-sales-replies` | [Sales reservation replies under RLS](sales-inbox-rls.md). |

## Run the executable

Use the .NET SDK from `global.json`, PostgreSQL and RabbitMQ. Configure the worker's two
restricted logins, `ConnectionStrings__Sales` and `ConnectionStrings__Inventory`, for separate
databases, and `ConnectionStrings__RabbitMq` for `setup` and `run`. Only `setup` also holds the
databases' owner connections (`ConnectionStrings__SalesSetup`, `ConnectionStrings__InventorySetup`):
it creates the two logins with their [declared grants](../WorkerLogins.cs), so the owner needs
role-creation authority and the logins must not exist yet. Every other workflow role refuses any
connection string besides the two logins and RabbitMQ, and verifies the logins' grants before any
business work. `QueuePrefix` names the queues
`<QueuePrefix>.<route>` and defaults to `wf1`. `setup`, `seed`, `run`, `start`, `read`,
`reserve-order`, `read-order`, `retry-compensation` and `process-sales-replies` require the
[admitted Organizations](../../modules/Access/README.md#admitted-organizations),
for example `AdmittedOrganizations__0=wholesale-alpha` and `AdmittedOrganizations__1=wholesale-beta`.
Workflow operator roles use `Organization`, which must be admitted. It defaults to the first
admitted Organization except for `process-sales-replies`, which requires it explicitly. `seed`,
`start`, `read`, `reserve-order`, `read-order` and `retry-compensation` register Sales with
`AddSalesOperatorDatabase`, so every Sales transaction carries that Organization and they also
work where the API's HTTP policies or the [reply policies](sales-inbox-rls.md) apply.

```sh
ConnectionStrings__SalesSetup='Host=localhost;Database=sales;Username=postgres;Password=***' \
ConnectionStrings__InventorySetup='Host=localhost;Database=inventory;Username=postgres;Password=***' \
  dotnet run --project samples/Wholesale/Worker -- --role setup
dotnet run --project samples/Wholesale/Worker -- --role seed --StockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd
dotnet run --project samples/Wholesale/Worker -- --role run
```

In another terminal with the same environment, start a request with a deadline of your choosing,
then read it:

```sh
dotnet run --project samples/Wholesale/Worker -- --role start --RequestId 384dd028-a593-434d-a625-501c490adff8 --StockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd --ExpectedVersion 2 --Quantity 1 --ReplyDeadline 2030-01-01T00:00:00Z
dotnet run --project samples/Wholesale/Worker -- --role read --RequestId 384dd028-a593-434d-a625-501c490adff8
```

The read returns the state already committed, so it can first show `Status` 1 (`AwaitingReply`).
Repeat `read` until the successful example reaches `Status` 3 (`Issued`), with
`RecordedStockVersion` 3 and `RemainingQuantity` 4. An identical `start` retry returns the same
command identity; changed inputs under the same request ID fail.

Seed needs a new stock ID each time. Code callers use
[IStockIssueRequests](../../modules/Sales/Sales.Contracts/IStockIssueRequests.cs) after
establishing Organization and actor context, as the `start` role does.

## Stock-issue progress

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

| State | Meaning |
| --- | --- |
| AwaitingReply | Request and command committed; Sales has not accepted an outcome. |
| NeedsAttention | The deadline passed without a reply. Inventory's outcome is unknown. |
| Issued | Inventory reported the issue. |
| Declined | Inventory reported NotFound, Conflict or InsufficientStock. |

The deadline poller marks at most 64 overdue requests per admitted Organization in each pass and
waits one second between passes. It does not cancel, resubmit or compensate; a valid late reply
still resolves the request. A reply that conflicts with an accepted outcome fails without
completing its inbox item.

## Transport and diagnostics

Publishers send persistent messages with mandatory routing and publisher confirmation. Intake
polls each route on its own channel, checks the producer header and admission, commits the inbox
receipt, then acknowledges. Invalid envelopes, receipt conflicts and payloads the inbox cannot
store are rejected without requeue; other failures are requeued. Logs carry the route and a
fixed reason or exception type, not payloads or credentials.

The producer header is not authentication: any holder of the shared demo credentials can claim
either producer. The sample declares no dead-letter exchange, so RabbitMQ discards rejected
deliveries; apply a dead-letter policy to the queues to retain them. `run` adds the
`Gloaming.Messaging` activity source and meter and the RabbitMQ client sources to OpenTelemetry;
see [Messaging observability](../../../../src/Gloaming.Messaging/docs/observability.md).

The integration suite runs these workflows with Testcontainers PostgreSQL and RabbitMQ:

```sh
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj --no-progress --no-ansi
```
