# Broker workflows

The broker transport runs the Sales and Inventory
[two-line reservation saga](compensating-reservations.md) over RabbitMQ. Each module commits its
own state with its [outbox and inbox](../../../../src/Gloaming.Messaging/README.md) rows in its own
database; no transaction spans both modules. [WorkflowBroker](WorkflowBroker.cs) owns the RabbitMQ connection
through [Gloaming.Messaging.RabbitMQ](../../../../src/Gloaming.Messaging/Gloaming.Messaging.RabbitMQ/README.md).

| Role | Purpose |
| --- | --- |
| `setup` | Applies the Sales and Inventory migrations, declares the three durable queues and creates the worker's two logins. |
| `seed` | Opens a new stock position and receives 5 units, leaving version 2. |
| `run` | Checks the logins and queues, then hosts the outbox, inbox and intake workers. |
| `reserve-order`, `read-order`, `retry-compensation` | Operate the [reservation saga](compensating-reservations.md). |
| `inspect-sales-outbox` | Prints the [Sales outbox backlog](#backlog-inspection). |

## Run the executable

Use the .NET SDK from `global.json`, PostgreSQL and RabbitMQ. Configure the worker's two
restricted logins, `ConnectionStrings__Sales` and `ConnectionStrings__Inventory`, for separate
databases, and `ConnectionStrings__RabbitMq` for `setup` and `run`. Only `setup` also holds the
databases' owner connections (`ConnectionStrings__SalesSetup`, `ConnectionStrings__InventorySetup`):
it creates the two logins with their [declared grants](../WorkerLogins.cs), so the owner needs
role-creation authority and the logins must not exist yet. Every other workflow role refuses any
connection string besides the two logins and RabbitMQ, and verifies the logins' grants before any
business work. `QueuePrefix` names the queues
`<QueuePrefix>.<route>` and defaults to `wf1`. `setup`, `seed`, `run`,
`reserve-order`, `read-order`, `retry-compensation` and `inspect-sales-outbox` require the
[admitted Organizations](../../modules/Access/README.md#admitted-organizations),
for example `AdmittedOrganizations__0=wholesale-alpha` and `AdmittedOrganizations__1=wholesale-beta`.
`seed`, `reserve-order`, `read-order` and `retry-compensation` use `Organization`, which must be
admitted and defaults to the first one. They register Sales with `AddSalesOperatorDatabase`, so
every Sales transaction carries that Organization and they also work where the API's HTTP
policies apply.

```sh
ConnectionStrings__SalesSetup='Host=localhost;Database=sales;Username=postgres;Password=***' \
ConnectionStrings__InventorySetup='Host=localhost;Database=inventory;Username=postgres;Password=***' \
  dotnet run --project samples/Wholesale/Worker -- --role setup
dotnet run --project samples/Wholesale/Worker -- --role seed --StockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd
dotnet run --project samples/Wholesale/Worker -- --role run
```

Seed needs a new stock ID each time. Then
[operate the saga](compensating-reservations.md) from another terminal with the same environment.

## Backlog inspection

`inspect-sales-outbox` prints one JSON line per route that `run` publishes from the Sales outbox,
with `RouteKey` and its `Backlog` snapshot across every Organization. It uses the worker's logins
and needs no broker, reads no payloads and claims nothing:

```sh
dotnet run --project samples/Wholesale/Worker -- --role inspect-sales-outbox
```

The [outbox observability contract](../../../../src/Gloaming.Messaging/docs/outbox-observability.md)
defines the snapshot.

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

The integration suite runs the workflow with Testcontainers PostgreSQL and RabbitMQ:

```sh
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj --no-progress --no-ansi
```
