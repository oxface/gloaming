# Sales commands and queries with Inventory stock reads

This scenario composes Sales draft commands and queries with Inventory stock queries in one
native service container. It belongs to the [Wholesale integration tests](../../README.md).

## Helpers

[`CqrsComposition`](CqrsComposition.cs) registers scoped tenant and actor accessors,
`AddSalesDatabase`, `AddInventoryDatabase`, `AddInventoryQueries`, `AddCustomerProfiles`,
`AddDraftOrderCommands`, `AddDraftOrderQueries` and `AddStockPositionQueries`.

- `CreateScope` opens a scope for an Organization (`wholesale-alpha` by default) and the human
  actor `cqrs-demo-human`.
- `SetupAsync` applies the Sales and Inventory migrations, stages the Sales and Inventory demo
  seeds and adds one stock position with 10 on hand and 7 reserved.

[`CqrsDemoData`](CqrsDemoData.cs) holds the fixed IDs, that stock position, and `Draft`, which
builds a draft for the Alpha customer with a limit of 100 and one `DEMO-NOTEBOOK` line.

## Journey

[`CqrsJourney`](CqrsJourney.cs) runs each step in its own scope:

1. It reads stock with at least 3 available and expects one position with 3 available.
2. It creates drafts with totals 40, 5 and 60, each in its own transaction.
3. It changes the first draft's line to 3 at 15, for a total of 45.
4. It changes that line to 7 at 15. Sales returns `LimitExceeded` for 105, and the context
   tracks no changes.
5. It searches inside a repeatable-read transaction, so count and page see one snapshot:

```csharp
var page = await search
    .ServiceProvider.GetRequiredService<IDraftOrderQueries>()
    .SearchAsync(
        new(CustomerNameContains: "Alpha", Currency: "EUR", MinimumTotal: 30, Limit: 1),
        cancellationToken
    );
```

The 5 EUR draft falls below the minimum. The count is 2, and the single-item page holds the
45 EUR draft at version 2.

## Tests that use it

- [`QueryTests`](../../Queries/QueryTests.cs) runs the journey and protects draft-order and
  stock queries.
- [`QueryTests.Authorization`](../../Queries/QueryTests.Authorization.cs) protects draft-order
  grants.
- [`QueryTests.Transactions`](../../Queries/QueryTests.Transactions.cs) protects caller-owned
  query snapshots.

Search filters, paging and grants are Sales policy; see the
[Sales module](../../../modules/Sales/README.md).
