# Sales command receipts

Sales adopts [Gloaming.CommandReceipts.EntityFrameworkCore.Postgres](../../../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md)
for cooperating-writer serialization, retained comparison and immutable result staging.
[SalesCommandReceipts](Sales/SalesCommandReceipts.cs) owns only the Sales codec and translation
of technical conflicts into the sample Contract exception. Admission, permissions, result/input
meaning, operation identity and native save/commit remain consumer code.

## Explicit callers

- Lifecycle HTTP creation calls `CreateNewAsync` with a required `operationId`. Sales assigns
  the draft ID and code; see the [HTTP contract](../../Api/README.md). Trusted native callers
  that supply an ID and code still use unreceipted `CreateAsync`.
- Draft submission accepts `SubmitDraftOrder(id, expectedVersion, operationId)` or HTTP
  `POST .../draft-orders/{id}/submit` with `{ "expectedVersion": 1, "operationId": "..." }`.
  Omission selects existing unreceipted submission. The client retains an ID before sending and
  reuses it after an uncertain response. Current UI flows do not automatically retain IDs.
- `RetryCompensationAsync(orderId, operationId, token)` requires an operation ID. Both local and
  broker workers accept `--role retry-compensation --OrderId ... --OperationId ...`, also on Sales
  storage where the HTTP policies protect `sales.command_receipts`, because their operator roles
  carry the Organization in `app.tenant_key` (`AddSalesOperatorDatabase`). A deliberate
  later operator decision needs a new ID; order/workflow identity alone is not action identity.

The key is the admitted Organization, a stable Sales operation namespace and logical action ID.
The create namespace is `create-draft:v1:` plus uppercase SHA-256 hex of the UTF-8 application
user ID. The creator belongs in the key, not just the compared input. Create compares the
supplied customer, currency, total limit and ordered lines, not the generated draft ID or code.
Submission comparison includes draft ID/expected version; retry comparison includes order ID.
These V1 inputs use an explicit JSON representation compared ordinally. Result V1 uses
the existing business DTO with required constructor fields and known reservation-status names.
This is consumer encoding, rather than arbitrary JSON equivalence selected by the library.

## Composition and transaction

`AddSalesDatabase`, `AddSalesHttpDatabase` and `AddSalesOperatorDatabase` explicitly register
receipt save validation with the existing capability
coordinator. The Sales model maps `sales.command_receipts`: it maps the provided record's ScopeKey
to `organization_key`, and composes existing tenant ownership/filtering. Native migrations and
storage selection remain in Sales. The library imports no Sales, Tenancy, Persistence or
Messaging types.

Draft submission queries the current Edit grant before receipt acquisition; inaccessible targets
remain NotFound even when a retained submission result exists. Creation has no
caller-selected resource to authorize; it checks the current Edit grant on a retained draft
before returning its original result for an equal retry. An inaccessible retained draft is
not recreated or re-granted. The sample operator path retains its existing
admitted Organization/identified-actor mandate; production operator authorization remains the
consumer's. Grant evaluation follows the native statement snapshot, not a new permission fence
at commit. A retained result itself grants no authority.

Inside the caller's ReadCommitted transaction, Acquire waits for any same-key writer and exposes
the original result or a new attempt. A new accepted business proposal retains its result before
the caller saves. Draft rejection leaves no receipt. Required allowance reactions, workflow
progress and any next outgoing request commit with the receipt in that same native transaction.
Creation commits its draft, lines and creator Edit grant with its receipt.
No completed receipt exists after rollback. A competing equal retry can then recover the original
result or make the decision if the owner rolled back.

Draft callers still own save/commit; Changed remains a proposal until committed. The HTTP adapter
supplies that boundary. The reservation service explicitly owns its existing transaction. Use
one acquired command per fresh context, and dispose the transaction/scope after any failure,
cancellation or uncertain commit. The helper does not retry or commit native work.

An old operator retry arriving after another refused release pauses the workflow again returns
the original retry result, without invoking the newly pending signal. That result can be older
than current progress; query current state separately. A new logical decision uses a new ID.
Generic workflow SignalAsync retains its existing contract; this is deliberate composition.

## Retention, RLS and deployment

Sales retains command receipts for its module lifetime, without expiry or automatic pruning.
Create receipts retain the accepted input and original draft snapshot independently of later
edits or grant revocation; returning that snapshot still requires a current Edit grant.
Explicit owner removal ends protection; old admitted IDs can execute again. Retire admission to
old actions before removing evidence if re-execution is forbidden. Storage and protected result
content are consumer operational choices; a retained reference can replace a full DTO when its
meaning remains retrievable.

The [Sales HTTP RLS composition](../../Api/README.md#restricted-logins-and-sales-row-security)
installs a native receipt tenant policy and grants the runtime SELECT and INSERT only. A replay
reads the admitted Organization's retained result; other Organizations' receipts stay hidden,
and the runtime can't replace or delete results. Native policies, grants and credential-holder trust
remain consumer configuration.

The Sales migration applies deterministic `C` collation to `organization_key` and `operation`
in `sales.command_receipts`.

Use the library's [V1 advisory-lock frame](../../../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md#deployment-and-result-readers)
for Sales receipt writers. Drain writers that use an incompatible frame before switching;
writers with different frames do not serialize the same command. In rolling deployments,
keep the frame, schema placement, comparison encoding and result readers compatible.

Sales continues to read/write its result V1; the receipt package does not migrate Sales
business DTOs. Unknown Sales formats and invalid retained enum fields
fail without signaling or changing an allowance. Neither receipts nor deployment proofs promise
exactly-once provider effects or reproduce HTTP status/header/body bytes.

## Proof ownership

[Draft proofs](../../IntegrationTests/Reactions/ReactionTests.Receipts.cs) cover concurrency,
conflict, rollback/save failure, cancellation, real process death, uncertain commit, permission
revocation, tenancy and the populated migration. [Signal proofs](../../IntegrationTests/Reservations/Local/CommandReceiptTests.cs)
cover atomic receipt/progress/outbox, concurrent retries, an old retry after a new pause and
invalid retained states. The [HTTP RLS proof](../../IntegrationTests/Api/RowSecurityTests.cs)
replays a receipt under actual PostgreSQL RLS. The [HTTP lifecycle proofs](../../IntegrationTests/Api/OrderLifecycleTests.cs)
exercise create replay, rollback, admission, creator scoping, permission checks and 409 mapping.

These are Sales integration proofs. The [independent family suite](../../../../src/Gloaming.CommandReceipts/tests/CommandReceipts.Tests/CommandReceipts.Tests.csproj)
protects the public [receipt contract](../../../../src/Gloaming.CommandReceipts/Gloaming.CommandReceipts.EntityFrameworkCore.Postgres/README.md)
in process: the lock, explicit rollback and an ambiguous commit. It kills no process; the draft
proofs above own real process death.
