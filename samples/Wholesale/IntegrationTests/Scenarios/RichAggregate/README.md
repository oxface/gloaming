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

## Journey

[`DraftOrderJourney`](DraftOrderJourney.cs) runs each step in its own scope:

1. It stages and commits `DRAFT-1` with a 100 EUR limit and two lines: 2 at 10 and 1 at 20.
2. In one batch it changes the first line to 3 at 10, adds a line of 1 at 15 and removes the
   second line. The total is 45 at version 2.
3. It changes the new line to 5 at 15. Sales returns `LimitExceeded` with limit 100 and
   requested 105, the context tracks no changes, and the journey rolls back.
4. It renames the customer through `ICustomerProfiles`.
5. `SearchAsync` returns version 2, two lines, total 45 and the new customer name.

Accepted draft commands follow the caller-owned transaction pattern below. The customer rename
is different: `ICustomerProfiles` owns its save and commit.

```csharp
await using var scope = DraftOrderComposition.CreateScope(provider);
var database = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
var result = await stage(scope.ServiceProvider.GetRequiredService<IDraftOrderCommands>());
if (result is not DraftOrderChangeResult.Changed)
    throw new InvalidOperationException("The draft operation did not stage an accepted proposal.");

await database.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The journey exposes the order and line IDs for the tests.

## Tests that use it

- [`OrderTests`](../../DraftOrders/OrderTests.cs) runs the journey and protects draft-order
  graph persistence.
- [`OrderTests.Persistence`](../../DraftOrders/OrderTests.Persistence.cs) protects root
  concurrency and tenant keys.

Draft rules, grants and queries are Sales policy; see the
[Sales module](../../../modules/Sales/README.md).
