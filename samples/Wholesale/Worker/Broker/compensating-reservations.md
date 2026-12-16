# Two-line reservation saga

Sales reserves stock for two order lines through Inventory, one line at a time. Each step
commits in its module's database. If Inventory refuses the second line, Sales releases the first
reservation as a later business operation.

```mermaid
flowchart LR
    A[Start] --> B[Reserve first line]
    B -->|refused| C[Declined]
    B -->|reserved| D[Reserve second line]
    D -->|reserved| E[Reserved]
    D -->|refused| F[Release first reservation]
    F -->|acknowledged| G[Compensated]
    F -->|refused| H[NeedsAttention]
    H -->|explicit retry| F
```

## Run it

Use the configuration and `--role setup` from [Run the executable](README.md#run-the-executable).
Seed two new positions with five units each at version 2, then start the workers:

```sh
dotnet run --project samples/Wholesale/Worker -- --role seed --StockId 0f7d6a52-4b3e-4c19-8e2a-6a1b9d3c5e70
dotnet run --project samples/Wholesale/Worker -- --role seed --StockId 40e38f42-6f51-416b-bdec-d9e84a5d1575
dotnet run --project samples/Wholesale/Worker -- --role run
```

In another terminal with the same environment, request two units from the first position and six
from the second. Inventory
refuses the second line and the saga releases the first:

```sh
dotnet run --project samples/Wholesale/Worker -- --role reserve-order --OrderId 38418f77-e5b9-4b28-bc83-e46e5a47d8e8 --FirstStockId 0f7d6a52-4b3e-4c19-8e2a-6a1b9d3c5e70 --FirstQuantity 2 --SecondStockId 40e38f42-6f51-416b-bdec-d9e84a5d1575 --SecondQuantity 6
dotnet run --project samples/Wholesale/Worker -- --role read-order --OrderId 38418f77-e5b9-4b28-bc83-e46e5a47d8e8
```

The commands print JSON with numeric statuses: `Compensated` is 5 and `Reserved` is 3. Quantities
within availability on both lines reach Reserved and keep both reservations. `FirstVersion` and
`SecondVersion` default to 2; `FirstQuantity` and `SecondQuantity` default to 1.

If Inventory refuses the release, the order waits in NeedsAttention. After investigating, run
`--role retry-compensation --OrderId ... --OperationId ...`. Keep the operation ID and reuse it
after an uncertain result: Sales returns the retained result through its
[command receipts](../../modules/Sales/command-receipts.md). A new retry decision needs a new ID.

## What each part shows

- [ReservationWorkflow](../../modules/Sales/Sales/ReservationOrders/ReservationWorkflow.cs)
  defines the saga with the [durable continuation runner](../../../../src/Gloaming.Messaging/docs/workflows.md).
  Inbox processing commits the next state, the next command and inbox completion together.
- [StockReservationHandler](../../modules/Inventory/Inventory/Reservations/StockReservationHandler.cs)
  reserves against the expected stock version and keeps one decision per reservation ID: a
  repeated reserve returns the original decision, and a repeated release changes nothing.
- `AddStockReservationOrders()` registers the Sales
  [IStockReservationOrders](../../modules/Sales/Sales.Contracts/IStockReservationOrders.cs) service
  and `AddStockReservationInbox()` the Inventory handler.

Successful reservations stay held; the sample has no shipping, expiry or cancellation.
