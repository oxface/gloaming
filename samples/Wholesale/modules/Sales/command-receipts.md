# Sales command receipts

Sales uses
[Gloaming.CommandReceipts.Postgres](../../../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.Postgres/README.md)
so that a client can retry selected commands with the same operation ID and receive the original
result. The library owns same-key serialization, input comparison and result retention.
[SalesCommandReceipts](Sales/SalesCommandReceipts.cs) owns the Sales input and result encoding
and translates the library's conflict into the Sales Contract's
`CommandReceiptConflictException`. Sales owns permissions, operation identity and transactions.

## Receipted commands

| Command | Operation | Compared input |
| --- | --- | --- |
| `CreateNewAsync` (HTTP draft creation) | `create-draft:v1:` plus the uppercase SHA-256 hex of the creator's application user ID | Customer, currency, total limit and lines |
| `SubmitAsync` with an `OperationId` | `submit-draft` | Draft ID and expected version |
| `RetryCompensationAsync` | `retry-reservation-compensation` | Order ID |

The receipt scope is the admitted Organization. `CreateNewAsync` assigns the draft ID and code,
so the creator's identity is part of the operation key. Submission without an `OperationId` is
not receipted. The [HTTP API](../../Api/README.md) accepts the operation ID in the create and
submit request bodies. When a
[reservation compensation](../../Worker/Broker/compensating-reservations.md) waits in
NeedsAttention, an operator retries it with either worker transport (add `--transport local` for
the local one). With the [Worker configuration](../../Worker/README.md) set:

```sh
dotnet run --project samples/Wholesale/Worker -- \
  --role retry-compensation --OrderId <order-guid> --OperationId <operation-guid>
```

Reuse an operation ID only to retry the same action; a new operator decision needs a new ID. A
reused ID with different input fails with `CommandReceiptConflictException`. Results are stored
as format 1 JSON of the Contract result type; any other format fails without repeating business
work. Sales keeps receipts for the module's lifetime. Operator retries also work where the HTTP
policies protect `sales.command_receipts`, because the operator roles carry the Organization in
`app.tenant_key` (`AddSalesOperatorDatabase`).

## Composition and authorization

[Sales registers its receipts](Sales/SalesDatabase.cs) under `SalesDbContext`, for every host that adds the
module, so the one storage verification that the [API](../../Api/ApiStorage.cs) and the
[worker](../../Worker/WorkerStorage.cs) run at startup covers the table. The operator roles, such as
`retry-compensation`, verify no table. [SalesCommandReceipts](Sales/SalesCommandReceipts.cs) runs the
store on the transaction the module's command began through `SalesDbContext`, so the tenant setting of
the row-security transaction applies to its SQL. The Sales model maps `sales.command_receipts` with
the store's columns and Sales tenant ownership on `scope_key`, only so that the Sales migration
creates the table and the HTTP row-security selection covers it; no Sales code reads or writes it
through EF. The API's
[Sales login](../../Api/README.md#restricted-logins-and-sales-row-security) holds SELECT and
INSERT on that table under a tenant policy, so it records and replays only its Organization's
results and can't replace or delete them.

Submission checks the current Edit grant before acquiring the receipt, so an inaccessible draft
returns NotFound even when a retained result exists. Creation checks the current Edit grant on
the retained draft before returning it. A retained result grants no authority.

A new result is inserted before the save and commits in the same Sales transaction as the
business change: the draft, lines and creator grant for creation, the allowance reservation for
submission, and workflow progress and the next outgoing request for a compensation retry. A
rollback leaves no receipt.

## Proof ownership

[Draft proofs](../../IntegrationTests/Reactions/ReactionTests.Receipts.cs) cover a concurrent
submission that waits for the owner and then replays or, with changed input, conflicts. They
also kill the submitting process after its save, both before and after commit, and check the
draft, allowance reservation and receipt together on recovery and replay. Other cases cover
failed required reactions, revoked permissions, independent Organizations and incompatible
result readers. [Signal proofs](../../IntegrationTests/Reservations/Local/CommandReceiptTests.cs)
cover atomic receipt/progress/outbox, concurrent retries, an old retry after a new pause and
invalid retained states. The [HTTP RLS proof](../../Tests/Api/RowSecurityTests.cs)
replays a receipt under PostgreSQL RLS. The [HTTP lifecycle proofs](../../Tests/Api/OrderLifecycleTests.cs)
exercise create replay, the stored input, admission, creator scoping, permission checks and the
409 response for a reused operation ID with different input. The library's
[behaviour suite](../../../../src/Gloaming.CommandReceipts/tests/TestSupport/ReceiptBehaviour.cs)
covers the receipt protocol in process on each database: the lock, explicit rollback and replay
from a new transaction. It kills no process; the draft proofs above own real process death.
