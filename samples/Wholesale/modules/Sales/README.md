# Sales consumer capabilities

Sales owns customer profiles, drafts, customer allowances and its durable stock workflows.
Business Contracts contain ordinary intent/result/query types. Native module persistence,
grants, business rules and transactions remain consumer-owned.

The [command-receipt consumer](command-receipts.md) adds safe equal retries for explicitly
selected draft submissions and operator compensation retries. Gloaming's independently selected
CommandReceipts package owns the technical protocol; Sales owns permissions, logical identities,
input/result meaning and native transaction composition.

## Customer profiles

`AddCustomerProfiles` registers the native profile service and its explicit accepted-change
audit. It does not register an outbox publisher or a directory export/listing service.
Profile name, address and audit commit in the existing service-owned transaction. Failed
saves roll back the operation; a retry uses a fresh scope. The profile version remains the
native concurrency token for profile changes.

Sales publishes no customer directory and has no listing/publication policy. The
stock/reservation compositions register and dispatch their workflow outbox explicitly.

## Private draft access

Register `AddSalesDatabase`, `AddDraftOrderQueries` and/or `AddDraftOrderCommands` with trusted
scoped actor/tenant accessors. Both draft registrations install the focused
`IDraftOrderAuthorization` implementation. The core Gloaming identity/tenancy libraries gain
no dependency on Access, EF permissions or FGA. Apply module migrations explicitly.

Sales grants Read or Edit for an Organization/draft and a human/system kind+key. Edit includes
Read. Query entry points require an identified actor and selected Organization and intersect
grants with tenant/business filters before detail/line loading, counts, totals and paging.
The grant table's tenant-inclusive FK prevents pointing at a draft in another Organization.
Overlapping grants use SQL EXISTS and do not duplicate resource results.

Existing-resource commands require a human, selected tenant and caller-owned native Sales
transaction, then select the target under Edit permission. Inaccessible/missing targets both
return NotFound. Edit permits submission subject to the existing aggregate/allowance rules.
Creation remains available to a trusted admitted human and stages an Edit grant for that
creator alongside the new draft. `Changed` is a proposal until the caller saves and commits;
rollback removes draft and creator grant together. Queries use database state, not unsaved
tracked grants/proposals.

`IDraftOrderAuthorization.IsAllowedAsync` supports late host checks, but does not substitute
for the checks already inside query/command entry points. Actor and tenant come from the
immutable operation, never method arguments controlled by a request. The host admits current
membership for fresh human operations and supplies explicit mandates for system work.
Membership administration and human initiator attribution confer no draft permission.

Grant checks follow native statement/transaction snapshots. Count and page use the same
predicate in two statements; choose a caller-owned RepeatableRead transaction for a common
snapshot, accepting older grant facts until it ends. A command decision is not a permission
fence at commit. Do not share a DbContext between concurrent branches or rebind contexts.

Migration creates an empty grant table and preserves old drafts without granting anyone
access. `DraftOrderAccessDemoSeed` is finite explicit setup for the HTTP demo, not a grant
editor, production backfill or reconciliation API. There is no runtime grant administration,
grant-change audit, role/group model, export/AI endpoint or automatic retry.
Privileged/raw/bulk writes and code bypassing these Contracts can bypass business protocols.
Draft visibility governs the lines/customer display fields returned here; independently
protected fields need their own selected capability and proof.

The [Sales HTTP RLS composition](../../Api/README.md#restricted-logins-and-sales-row-security)
calls `AddSalesHttpDatabase(connection)`. A stateless native EF model
customizer selects eight existing ownership mappings with `.WithRls`, including order
allowances, profile audit and append-only command receipts;
EF caches this model separately from ordinary Sales options. No relational table/column or
snapshot changes. Registration installs the capability and `UseRls` once.
This composition requires caller-owned transactions for all EF commands, including queries and
authorization checks. Its finite host installer applies the module's HTTP policies and
grants restricted credentials; it does not enable grant administration, allowance creation,
transport or workflow rights. Draft grants, audit entries and receipts are append-only.
`AddSalesDatabase` without row security remains for trusted hosts (the workers' finite setup, on
the table owner's connection; their cross-Organization `run` role, on its
[restricted login](../../Worker/WorkerLogins.cs); and the scenario proofs) that rely on EF
filters and save validation, without database tenant enforcement. The workers'
one-Organization operator roles call `AddSalesOperatorDatabase(connection)`: the same
eight-table model with `UseRls` in `RlsScope.TransactionOrConnection`, so connections EF opens
for reads outside a transaction also carry the Organization, and their receipt, workflow and
outbox writes pass either the HTTP or the reply policies when one set is applied. Database
tenant equality supplies no within-tenant permission,
authentication or protection from tenant-setting forgery by the credential holder.

The separate [reservation reply processor](../../Worker/Broker/sales-inbox-rls.md) uses
`AddSalesReservationReplyDatabase` and `AddAdmittedStockReservationReplies` with a host-established
immutable Organization/system-actor scope. The inbox processor still owns its native transaction,
saves and commit. A different stateless model selects workflow/inbox RLS and keeps named ownership
filters; the admitted handler checks existing context rather than initializing it again. The
original handler continues to establish context from an admitted message before the same workflow
continuation logic. Its existing `AddStockReservationOrders` registration remains available.
This consumer profile adds no Gloaming interface, ordinary Sales schema migration or general
worker bootstrap.

Both selected models use one setting, `SalesRowSecurityPolicies.TenantSetting`.
`SalesRowSecurityPolicies` applies each model's tenant policies with the library's
[`ApplyAsync`](../../../../src/Gloaming.Persistence/Gloaming.Persistence.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify):
the eight HTTP tables (profiles, addresses, drafts, draft lines, draft grants, order allowances,
audit entries and command receipts), and the workflow and inbox tables for reservation
replies. The two models select different tables, so applying one never touches the other's
policies. The reply deployment's command-specific outbox policies are not tenant policies; they
are a hand-written
[reply policy migration](Sales/RowSecurity/ReplyPolicies/20261211033837_EnableReplyPolicies.cs)
with its own context and history table in the `sales` schema. Only the deployment that selects a
set applies it, with the table owner after the ordinary migrations, so the ordinary Sales
migrations stay policy-free for hosts that don't select row security. `SalesRowSecurityPolicies`
also runs the library's deployed-policy verifier against the matching selected model, rejecting
restrictive policies Sales doesn't deploy; hosts add their own grant checks. Apply the ordinary
history with `--context SalesDbContext` when using `dotnet ef`, because the assembly also
contains the reply policy context.

## Executable usage and evidence

- [HTTP identity/admission](../../Api/README.md#private-draft-permissions) composes late resource checks, queries and antiforgery-protected versioned edits.
- [CQRS consumer](../../IntegrationTests/Scenarios/Cqrs/README.md) exercises complete permitted selection and native snapshot timing.
- [HTTP RLS proofs](../../IntegrationTests/Api/RowSecurityTests.cs) exercise restricted-role enforcement through `UseRls`, including receipt replay.
