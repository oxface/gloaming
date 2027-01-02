# Sales module

Sales owns customer profiles, private draft orders, customer order allowances and compensating
stock reservations. Its tables live in the tenant-owned `sales` schema. Hosts register each
capability explicitly and apply the module's migrations in their setup modes.

| Registration | Capability | Gloaming library |
| --- | --- | --- |
| `AddSalesDatabase`, `AddSalesHttpDatabase`, `AddSalesOperatorDatabase` | Sales context, tenant ownership and save guards; the last two add [row security](#row-security) | [Tenancy](../../../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore/README.md) |
| `AddCustomerProfiles` | Versioned profile edits with an audit entry | [Auditing](../../../../src/Gloaming.Auditing/Gloaming.Auditing.EntityFrameworkCore/README.md) |
| `AddDraftOrderQueries`, `AddDraftOrderCommands` | Private drafts and submission with an allowance reaction | [Event reactions](../../../../src/Gloaming.EventReactions/Gloaming.EventReactions.EntityFrameworkCore/README.md), [command receipts](command-receipts.md) |
| `AddStockReservationOrders` | The compensating reservation workflow with Inventory | [Inbox](../../../../src/Gloaming.Messaging/docs/inbox.md), [workflows](../../../../src/Gloaming.Messaging/docs/workflows.md), [command receipts](command-receipts.md) |

## Customer profiles

`ICustomerProfiles.ChangeAsync` replaces a customer's display name and address line as one
versioned edit. It requires a human actor. The service begins its own transaction and commits
the profile change with its audit entry. A stale version returns Conflict and leaves the
accepted profile unchanged. A database serialization failure (`40001`) or deadlock (`40P01`) is
not a Conflict and escapes as an exception, here and from the draft commands:
[`DatabaseFailures`](../../../../src/Gloaming.EntityFrameworkCore/README.md#serialization-failures-and-deadlocks-on-postgresql)
recognizes both.

## Private drafts

Sales grants Read or Edit on one draft to a human or system actor; Edit includes Read. Queries
and existing-draft commands require an identified actor and a selected Organization, and they
filter by grant before loading details, counts, totals and pages. A missing draft and an
inaccessible draft both return NotFound. The grant table's foreign key includes the Organization,
so a grant cannot point at another Organization's draft. Sales has no grant administration API;
`DraftOrderAccessDemoSeed` stages the demo grants.

Draft commands require a human actor. Like `ICustomerProfiles`, each command begins its own
Sales transaction, saves and commits, so call it without one and use a fresh operation scope after
a rejected command. `Changed` is committed; every other result changed nothing. Creating a draft
also grants its creator Edit. Submission raises `DraftSubmitted`, and the
`ReserveCustomerAllowance` reaction reserves the customer's allowance in the same save. A missing
allowance returns `AllowanceUnavailable` and an exceeded one `LimitExceeded`, and the draft stays
unsubmitted. Reads use the caller's Sales transaction, or one of their own.

`IDraftOrderAuthorization.IsAllowedAsync` lets a host check a permission itself; the API's
draft authorization handler uses it. The query and command entry points still check grants.
Actor and Organization come from the established operation context, never from arguments.

## Row security

`AddSalesHttpDatabase(connection)` selects PostgreSQL row security for eight tables: customer
profiles and addresses, drafts, draft lines, draft grants, order allowances, audit entries and
command receipts. Every EF command, including queries, then needs a transaction: the module's
commands and reads begin one. The [API](../../Api/README.md#restricted-logins-and-sales-row-security) uses it with its
restricted Sales login, and its finite setup uses it to seed on the table owner's connection. The
Worker's one-Organization operator roles call
`AddSalesOperatorDatabase(connection)`: the same model registered with
`RlsScope.TransactionOrConnection`, so connections EF opens for reads outside a transaction also
carry the Organization. `AddSalesDatabase`, without row security, is for trusted hosts that rely on
EF filters and save guards: the workers' finite setup on the table owner's connection and
their cross-Organization `run` role on its [restricted login](../../Worker/WorkerLogins.cs).

`SalesRowSecurityPolicies` deploys and checks the policies, using the `TenantSetting` setting.
`ApplyHttpAsync` runs the library's
[`ApplyAsync`](../../../../src/Gloaming.Tenancy/Gloaming.Tenancy.EntityFrameworkCore.Postgres/README.md#deploy-policies-apply-then-verify)
as the Sales table owner after the ordinary migrations, which contain no policies.
`VerifyHttpAsync` runs the library verifier against the same model and also fails on any
restrictive policy.

## Executable usage and evidence

- [HTTP draft permissions](../../Api/README.md#private-draft-permissions) composes admission,
  late resource checks, queries and antiforgery-protected versioned edits.
- The [query tests](../../Tests/Queries/QueryTests.cs) exercise permitted selection and
  snapshot timing.
- [HTTP RLS proofs](../../Tests/Api/RowSecurityTests.cs) exercise the restricted role
  through the module's row-security registration, including receipt replay.
