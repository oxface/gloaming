> This directory owns fixtures and journeys for [Wholesale integration tests](../../README.md).
> Use the [Wholesale application](../../../README.md) for API, worker and maintenance commands.
> Run tests with `dotnet test --project samples/Wholesale/IntegrationTests/Wholesale.IntegrationTests.csproj`.

# Native CQRS consumer journey

Sales commands stage accepted domain decisions; Sales queries return current read
shapes from the same storage. Inventory availability is read through its typed
Contracts. Native scoped DI selects the concrete implementations. The composition
and policies belong to this sample; no CQRS library or registration runtime is added.

The [CQRS journey](CqrsJourney.cs) reads on-hand 10 minus reserved 7, creates three Sales drafts,
changes one total from 40 to 45 and rejects a total of 105 against its limit of 100.
It searches the joined current draft/customer view with a minimum total of 30:
two matches, one result on the first page. The cheap draft is filtered before paging.
Reading availability does not reserve stock or establish that a draft can be fulfilled.

## Run and verify

Run the [owning Wholesale integration suite](../../README.md). The normal journey uses a
fresh disposable PostgreSQL database and fixture identities, not real authentication or
tenant admission. Sales grants the creating human Edit, which includes Read; another
identity gets no implicit access. The fixture is not a deployment initializer; the
[HTTP RLS proofs](../../Api/RowSecurityTests.cs) cover restricted runtime credentials and native RLS.

## Concrete consumer pattern

[`CqrsComposition`](CqrsComposition.cs) explicitly registers tenant/actor accessors,
native module DbContexts, `AddDraftOrderCommands`, `AddDraftOrderQueries`,
`AddInventoryQueries` and `AddStockPositionQueries`. Each operation gets its own
scope and immutable context. There is no handler discovery or untyped dispatch.

The command path in [`CqrsJourney`](CqrsJourney.cs) retains normal native control:

```csharp
await using var transaction = await sales.Database.BeginTransactionAsync(cancellationToken);
var result = await commands.ChangeLinesAsync(request, cancellationToken);
// Inspect Changed / Conflict / LimitExceeded, etc. Changed is still a proposal.
await sales.SaveChangesAsync(cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

The caller owns the scope, context, transaction, save, commit and disposal. Rejected
decisions leave no partial candidate. Storage/concurrency failures need rollback,
disposal and a fresh decision; no implicit retry is supplied. Domain rules, expected
versions and existing human/tenant checks remain in Sales. Submission and its local
required reactions still use the current Gloaming.EventReactions composition;
this journey exercises ordinary draft creation/editing rather than submission.

The read side uses separate typed operations:

```csharp
var available = await inventoryQueries.ReadAvailableAsync(3, cancellationToken);
var page = await draftQueries.SearchAsync(
    new SearchDraftOrders(CustomerNameContains: "Alpha", Currency: "EUR",
        MinimumTotal: 30, Offset: 0, Limit: 2), cancellationToken);
```

Sales' internal `DraftOrderReadView` is an unmapped query shape. Its native EF
query joins draft/customer on organization and customer ID, and derives line
count/total from Sales' relational children. `DraftOrderFilters` composes ordinary
`IQueryable` predicates over that joined shape; filtering precedes count, sorting
by total then ID, and offset/limit. Existing `ReadSummaryAsync` reuses the same view.
Neither rows nor `IQueryable` cross module Contracts. Sales' correlated grant EXISTS
predicate runs before detail loading, totals, count and paging. Read/Edit overlap cannot
duplicate draft results. Read-only subjects cannot stage edits or submission; the same
checks run on direct Contract calls. See [Sales permissions](../../../modules/Sales/README.md).

All supplied filters combine with AND. Name matching is a literal case-sensitive
substring, including `%` and `_`; currency matches exactly. Inputs are not trimmed
or case-normalized. Missing filters impose no predicate. Negative minimum totals
or offsets, whitespace-only supplied strings and limits outside 1–100 are rejected.
An empty or beyond-end page retains the total count of filtered matches. Results
are untracked database values: pending tracked proposals are absent until saved,
and another connection sees them only after commit. Reads never save or repair data.

Count and page are two sequential statements over the same filtered query. Under
read committed, a concurrent commit can change membership between them. For a
common snapshot, the caller explicitly wraps the read in a native transaction:

```csharp
await using var snapshot = await sales.Database.BeginTransactionAsync(
    System.Data.IsolationLevel.RepeatableRead, cancellationToken);
var page = await draftQueries.SearchAsync(request, cancellationToken);
await snapshot.CommitAsync(cancellationToken);
```

Each read operation is sequential on its DbContext. Deterministic sorting does not
freeze later offset pages across independent operations. This is not cursor paging
or an export protocol. No cross-module snapshot/transaction is established by
separate Sales and Inventory reads, even though they share one physical database.

Inventory's existing `StockPositionFilters.WithAvailableAtLeast` filters JSONB
on-hand minus reserved before materialization and joins module-owned inline state
to its stream header on the complete tenant/stream key. It validates selected
inline metadata without replaying history. Its positive quantity guard and its zero
fallback for a missing reserved field remain Inventory policy. Sales command reference
validation uses `IStockCatalog`; it never joins Inventory tables.

## Authorization and query cost

Direct human and system grants and HTTP tests cover sparse grants, revocation,
tenant-colliding IDs and count/page snapshot changes. The HTTP host's restricted Sales login
adds row security, with its own table inventory, transaction requirements and limits. Permission
is evaluated during each read or operation and can change before commit.

The consumer owns registrations, operation scopes, native queries and transaction
selection. The page-size limit bounds returned results. Consumers still need to
account for offset scan and aggregate-query cost.
