# Draft order with relational lines

This scenario edits a Sales draft order, a state-stored aggregate whose lines are child rows in
`sales.draft_orders` and `sales.draft_order_lines`. It has no event stream.

## Helpers

[`DraftOrderComposition`](DraftOrderComposition.cs) registers scoped tenant and actor
accessors, `AddSalesDatabase`, `AddInventoryDatabase`, `AddInventoryQueries`,
`AddCustomerProfiles`, `AddDraftOrderCommands` and `AddDraftOrderQueries`.

- `CreateScope` uses an Organization (`wholesale-alpha` by default) and the human actor
  `draft-demo-human`.
- `SetupAsync` applies the Sales and Inventory migrations and stages the Sales and Inventory
  demo seeds, which supply the customer and the `DEMO-NOTEBOOK` catalog entry.

Sales reaches the catalog through `Inventory.Contracts` only.

## Calling the draft commands

`IDraftOrderCommands` and `ICustomerProfiles` own their save and commit. The tests instead stage
drafts through the module's internal `DraftOrderStaging`, which leaves the save and the
transaction to its caller, so that they can hold the transaction open.

```csharp
await using var scope = DraftOrderComposition.CreateScope(provider);
var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var result = await scope
    .ServiceProvider.GetRequiredService<DraftOrderStaging>()
    .ChangeLinesAsync(changes, cancellationToken);
if (result is not DraftOrderChangeResult.Changed)
    return;

await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

## Tests that use it

- [`OrderTests`](../../DraftOrders/OrderTests.cs) protects draft-order graph persistence.
- [`OrderTests.Persistence`](../../DraftOrders/OrderTests.Persistence.cs) protects root
  concurrency and tenant keys.

Draft rules, grants and queries are Sales policy; see the
[Sales module](../../../modules/Sales/README.md).
