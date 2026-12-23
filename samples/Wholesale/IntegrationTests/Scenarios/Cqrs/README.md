# Sales draft commands and queries

This scenario composes Sales draft commands and queries with the Inventory stock catalog in one
native service container. It belongs to the [Wholesale integration tests](../../README.md).

## Helpers

[`CqrsComposition`](CqrsComposition.cs) registers scoped tenant and actor accessors,
`AddSalesDatabase`, `AddInventoryDatabase`, `AddInventoryQueries`, `AddCustomerProfiles`,
`AddDraftOrderCommands` and `AddDraftOrderQueries`.

- `CreateScope` opens a scope for an Organization (`wholesale-alpha` by default) and the human
  actor `cqrs-demo-human`.
- `SetupAsync` applies the Sales and Inventory migrations and stages the Sales and Inventory
  demo seeds.

[`CqrsDemoData`](CqrsDemoData.cs) holds `Draft`, which builds a draft for the Alpha customer with a limit of 100 and one `DEMO-NOTEBOOK` line.

## Tests that use it

- [`QueryTests`](../../Queries/QueryTests.cs) protects draft-order queries.
- [`QueryTests.Authorization`](../../Queries/QueryTests.Authorization.cs) protects draft-order
  grants.
- [`QueryTests.Transactions`](../../Queries/QueryTests.Transactions.cs) protects caller-owned
  query snapshots.

Search filters, paging and grants are Sales policy; see the
[Sales module](../../../modules/Sales/README.md).
