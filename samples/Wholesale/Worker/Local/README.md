# Local reservation workflow

With `--transport local`, the Worker runs the Sales [reservation saga](../Broker/compensating-reservations.md)
and Inventory reservation decisions without a broker. Sales and Inventory keep separate
databases and transactions. Four standard Gloaming workers relay each module's outbox and
process each module's inbox; the [workflow contract](../../../../src/Gloaming.Messaging/docs/workflows.md)
states what in-process delivery must preserve.

## Handoff

The [Sales outbox dispatcher](LocalWorkflowComposition.cs) claims only `inventory.reserve-stock`
and `inventory.release-reservation`. The [command publisher](Delivery/ReservationPublishers.cs)
delivers those messages to Inventory's
[IStockReservationIntake](../../modules/Inventory/Inventory.Contracts/IStockReservationIntake.cs).
`Reservations/Local/RouteSelectionTests` checks that a reservation publishes while an unselected
row stays unclaimed.
The reply publisher delivers Inventory outbox messages to Sales'
[IStockReservationOutcomeIntake](../../modules/Sales/Sales.Contracts/IStockReservationOutcomeIntake.cs).
Neither publisher opens a receiver's DbContext or tables. These intakes are trusted in-process
entry points, not authenticated APIs.

Each intake validates the delivery, opens a fresh scope and transaction, retains the message in
the receiver's inbox and returns after commit. The receiver's inbox worker later commits the
business change, inbox completion and any outgoing message together. A successful intake means
receipt, not a confirmed order; read the order for its progress.

```mermaid
sequenceDiagram
    participant S as Sales transaction
    participant R as Sales outbox relay
    participant I as Inventory intake
    participant W as Inventory inbox worker
    S->>S: Save process and outgoing command; commit
    R->>I: Typed reservation delivery
    I->>I: Retain inbox row; commit
    I-->>R: Durable receipt
    R->>R: Mark outgoing delivery complete
    W->>W: Decide, retain result and reply; commit
    Note over S,W: Reply follows the same durable handoff to Sales
```

## Run

Use two PostgreSQL databases and configure both connection strings and the
[admitted Organizations](../../modules/Access/README.md#admitted-organizations). No RabbitMQ
setting is needed. `setup` applies the module migrations; `run` refuses to start while
migrations are pending.

```sh
export ConnectionStrings__Sales='Host=localhost;Database=local_sales;Username=postgres;Password=***'
export ConnectionStrings__Inventory='Host=localhost;Database=local_inventory;Username=postgres;Password=***'
export AdmittedOrganizations__0=wholesale-alpha AdmittedOrganizations__1=wholesale-beta
dotnet run --project samples/Wholesale/Worker -- --transport local --role setup
dotnet run --project samples/Wholesale/Worker -- --transport local --role seed --StockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd
dotnet run --project samples/Wholesale/Worker -- --transport local --role seed --StockId 40e38f42-6f51-416b-bdec-d9e84a5d1575
dotnet run --project samples/Wholesale/Worker -- --transport local --role start --OrderId 38418f77-e5b9-4b28-bc83-e46e5a47d8e8 --FirstStockId 8c6e282e-d9ec-455a-8fab-d114c176a7cd --SecondStockId 40e38f42-6f51-416b-bdec-d9e84a5d1575 --SecondQuantity 6
dotnet run --project samples/Wholesale/Worker -- --transport local --role run
```

Seed opens a new position with five units at version 2. Here, `start` requests two units on
the first line by default and six on the second, so the order reaches Compensated. Two units on
both lines reach Reserved. In another terminal with the same environment, use
`--transport local --role read --OrderId ...`, or `--transport local --role retry-compensation
--OrderId ... --OperationId ...` after a refused release. Operator roles act in `Organization`,
which must be admitted and defaults to the first one. `LeaseSeconds` sets the outbox lease and
defaults to 10.

The integration suite's local proofs use PostgreSQL only and launch the Worker executable to show
recovery after process death:

```sh
dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj
```
